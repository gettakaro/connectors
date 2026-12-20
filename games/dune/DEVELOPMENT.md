# Dune: Awakening connector — development

Operator documentation is in [README.md](README.md). This file is for people who build, change or re-verify the
connector.

## Layout

```
sidecar/   Node 22 + TypeScript — the connector. Speaks the Takaro Generic Connector Protocol.
  src/dune/      the battlegroup adapter: pg.ts (read-only roster/inventory/life state),
                 rmq.ts (chat in/out), gm.ts (the GM command bus + publishers),
                 presence.ts / presence_diff (connect/disconnect/death from the roster),
                 bans.ts (connector-owned bans), catalogue.ts, config.ts
  src/takaro/    the protocol side: identify, request/response, gameEvent, delivery confirmation
  src/testing/   mockBattlegroup — an in-process Postgres+RabbitMQ double; fixtures/
  src/__tests__/ the unit + wire suites
  scripts/gen-catalogue.mjs   builds data/items.json (see data/ATTRIBUTION.md)
mod/       C++17, builds libtakaro-dune.so (LD_PRELOAD into the MAP server process only)
  src/       resolve.cpp reflect.cpp uobj.cpp objpool.cpp gamethread.cpp hooks.cpp livehooks.cpp
             http.cpp query.cpp players.cpp presence.cpp presence_diff.cpp events.cpp
             events_parse.cpp perf.cpp state.cpp common.cpp main.cpp
  docs/      API.md — the plugin's HTTP contract (the source of truth for both sides)
             gamethread-policy.md — what may touch the game thread, and its budget
  tests/     host unit tests (JSON, ring buffer, redaction, log grammar, resolver bookkeeping)
  tools/     sigderive.py, vtprobe.py — offline binary inspection
  build.sh, Dockerfile.build, Makefile
scripts/build-release.sh
docker-compose.example.yml, version.txt, CHANGELOG.md
```

## Configuration model

`src/dune/config.ts` reads every `DUNE_*` setting from the environment once, at start. The four Takaro connection
settings (`TAKARO_REGISTRATION_TOKEN`, `TAKARO_IDENTITY_TOKEN`, `TAKARO_WS_URL`, `TAKARO_SERVER_NAME`) come from
`src/takaro/settings.ts` instead, and can change while the sidecar runs:

- Sources: the environment, and the `.env` file at `TAKARO_CONFIG_FILE` (default `../.env` beside the sidecar folder;
  the compose example mounts its own folder read-only at `/takaro-config` and points there). Only those four keys are
  read from the file.
- Precedence: a non-empty environment value wins at start. The file is re-read every
  `TAKARO_CONFIG_POLL_MS` (5000) and compared by text; once a key's file value differs from what the file said at
  start, the file wins for that key. compose bakes `--env-file` values into the container at create, so this is what
  lets a saved `.env` take effect without `up -d`. A failed read keeps the current settings.
- A changed effective value calls `TakaroWsClient.reconfigure`: drop the socket, reset the backoff, connect at once.
  Late callbacks of the dropped socket are ignored (`this.ws !== ws`); shutdown wins over a pending reconfigure.
- Reconnect (`reconnectDelay` in `src/takaro/client.ts`): a connection that stayed identified for 5 s counts as
  stable; when it drops, the first retry waits 150-450 ms (`TAKARO_RECONNECT_FAST_MS`, 300, jittered 0.5x-1.5x).
  Each further failed attempt doubles from `TAKARO_RECONNECT_BASE_MS` (2000) up to `TAKARO_RECONNECT_MAX_MS` (60000)
  and waits a random 50-100% of that step. A dead link is closed after two unanswered pings (5 s apart) or 20 s
  without a frame, and an opening socket gives up after 10 s.
- No registration token: no socket, a `TAKARO_REGISTRATION_TOKEN not set` banner. A rejected identify: a banner with
  only the error's name, message and HTTP status (Takaro errors can embed an `x-takaro-token` JWT; the logger also
  redacts JWTs), then retry with backoff.
- Identity: a configured `TAKARO_IDENTITY_TOKEN` is used as is and never copied anywhere. Without one, the sidecar
  uses `TAKARO_DATA_DIR/takaro-identity.json`, generating a UUID into it on the first start. That file is the only
  thing the sidecar writes about its config: the `.env` is mounted read-only in Docker, and `/data` is the volume
  every upgrade keeps anyway (it also holds the bans).
- Server name: Takaro uses it only when it creates the record, and names are unique per domain (a deleted record keeps
  its name reserved for a while). The default is `Dune (<first 8 identity characters>)`; a 409 gets its own banner.

**Ownership rule: game truth lives in the plugin, Takaro protocol shape lives in the sidecar.** Never parse Takaro
DTOs in C++; never guess game state in TypeScript. Change `mod/docs/API.md` first, then both sides.

## Architecture

A self-hosted Dune server is a **battlegroup**, not a process: `igw-postgres`, a **game** RabbitMQ, an **admin**
RabbitMQ, a `text-router` (which is also the brokers' HTTP auth backend), a `bg-director`, a `gateway` that registers
the world with Funcom Live Services, and one UE5 map server per map. There is **no RCON**, no kill feed and no
documented log grammar. So the connector is an out-of-process adapter plus an optional in-process plugin:

```
sidecar/ (Node 22)
  ├─ Postgres, READ-ONLY: player_state ⋈ accounts ⋈ encrypted_accounts ⋈ actors for the roster
  │   (gameId = FLS id, steamId = accounts.platform_id), inventories ⋈ items, life state
  ├─ game RabbitMQ: consumes chat from exchange `chat.intercept` (rk `#`); publishes on
  │   `chat.whispers` (rk = the player's funcom id) and the `chat.map` fan-out
  ├─ GM command bus — the ONLY write path: publish to exchange `heartbeats` rk `notifications`
  │   with {"Version":2,"AuthToken":…,"MessageContent":"<inner JSON>"} and AMQP user_id=fls.
  │   Publishers: amqp | docker-exec | kubectl-exec (see README.md)
  ├─ every mutation READS BACK the effect before answering success, else 409 verified:false
  ├─ owns bans (Dune has none): bans.json + kick-on-sight + connector-side expiry
  └─ Takaro: outbound WebSocket, events held until confirmed, persisted cursor
mod/ libtakaro-dune.so — LD_PRELOAD into DuneSandboxServer-Linux-Shipping (UE 5.2.1)
  ├─ the ELF is STRIPPED: no function symbols at all. Resolution is anchored on RTTI
  │  (_ZTV* vtables, ~43k of them) and validated at boot — 37275/37275 class identity matches
  ├─ reads every UPROPERTY offset through the engine's own reflection at runtime
  ├─ hooks ProcessEvent (slot verified once by a fired detour) and PostLogin/OnNetCleanup on
  │  LIVE objects only; the name filter costs 24–30 ns/call
  ├─ no engine Tick is reachable, so the job pump rides ProcessEvent under TAKARO_TICK_BUDGET_US
  └─ HTTP API on 127.0.0.1:18890, Bearer token — see mod/docs/API.md
```

**Identity.** `DunePlayerState` carries no FLS id UPROPERTY, so the plugin cannot name players on its own: it reports
a controller/pawn actor reference and the sidecar joins that to Postgres. The plugin's `PostLogin` persona is the
Funcom **account** name, not the character name — Postgres wins on any disagreement.

## Build and test

```bash
cd sidecar && npm ci && npm run typecheck && npm test
cd ../mod && ./build.sh --tests        # debian:bookworm toolchain container; --native to build on the host
```

The plugin is built on `debian:bookworm` (glibc 2.36) with libstdc++/libgcc linked statically, deliberately: the Dune
server image is Ubuntu 24.04 with glibc 2.39, and building *on* 2.39 would produce a `.so` that refuses to load
anywhere older. `build.sh` refuses to emit a `.so` with an undefined strong symbol — the dynamic loader fails the
**whole process** on a bad preload, which once left a map server crash-looping.

`DEBUG_CORRUPT_SIG=<name> ./build.sh` produces a deliberately broken build; it must degrade exactly one capability in
`/health` and leave everything else working. That is the self-degrade proof.

## Targets and releases

The server build this connector is made for is pinned in `catalog/dune/targets/`, and every script reads it from
there: `scripts/lib-target.sh` resolves it through `maintenance/bin/takaro-maint targets resolve`, so no script here
holds a copy of the Steam app, the depot manifest, the image tag, a dependency URL or an artifact name.

```
maintenance/bin/takaro-maint targets list --game dune --format table
maintenance/bin/takaro-maint build --game dune --target linux-27415493 --version 0.1.0 --out dist
scripts/build-release.sh <version> <out-dir> [--target <id>]     # the same build, directly
```

Both halves are built inside the one image the target pins as its toolchain: `node:*-bookworm` (not slim) carries the
g++ the plugin needs on the same glibc 2.36 as above, so one pinned image covers the TypeScript and the C++ without
either of them being built on a host toolchain. `check-exact-source.mjs` runs first and refuses a lockfile that no
longer resolves to the recorded dependency tarballs. The artifacts are named after the target
(`takaro-dune-sidecar-linux-<build>-<version>.tar.gz`) and each carries a `.meta.json` and a `takaro-target.json`, so
what is installed can always say which build it was made for. The build refuses to ship wiki data
(see below).

Two things this connector does **not** get from the shared machinery yet, both recorded in the target's notes:
`takaro-maint install --game dune` (the depot is a bundle of container images, and the shared Steam install path has
no `docker load` seam), and `takaro-maint verify` (a world is only joinable with an operator's own Funcom token, and
no hosted runner holds 15 GB of images) — which is why the workflow passes `runtime: false` and the target declares
`verification.required: contract`. Runtime proof is produced on the dev-servers rig against this exact pin.

## Game profile

Identify always carries `game: "dune"` and `connector: { name: "takaro-dune", version }`; the version is
`sidecar/src/version.ts`, which release-please keeps equal to `version.txt` (a unit test checks it). On protocol 1
the manifest adds `game.profile` with the display name, the icon (`assets/icon-256.png`, revision = first 12 hex of
its sha256) and the game build when known, and the sidecar answers `getGameIcon` with the whole PNG.

- The icon is embedded as `sidecar/src/takaro/gameIcon.generated.ts` because `Dockerfile.dev` only sees `sidecar/`.
  After changing the PNG run `npm run icon` (a test fails while the two differ).
- The game build is the `LogNetVersion: … DuneSandbox <build>, NetCL: …` line the map server logs at boot. The
  sidecar reads the head of `DUNE_LOG_FILE` at start and follows the tail, so a map restart on a new build sends a
  `capabilities` replacement. Without `DUNE_LOG_FILE` the version is omitted. The Postgres database name
  is not the build: it carries a content version that lags it (build 1.5.3.7 ran on `dune_sb_1_5_3_0`).

## The item catalogue

`sidecar/data/items.json` and `entities.json` hold the game's own English names and ship in every release, so a fresh
install needs no network to list items and NPCs. For a new server build, regenerate both and commit them:

```bash
pip install pyooz
scripts/extract-catalogue.py --paks <server>/DuneSandbox/Content/Paks --build <steam build id>
```

The paks are inside the map server image (`/home/dune/server/DuneSandbox/Content/Paks`). One table serves every target:
an item an older server does not know yet is refused by the game and reported as a failed give.

`npm run catalogue` (also run by the Docker build) adds `wiki-items.json`: descriptions, and items newer than the
table. It is CC BY-NC-SA and therefore never committed or released; read `sidecar/data/ATTRIBUTION.md`.

The one hard rule for both: `code` is what the game takes, `name` is what a player reads, and a row without a human
name is **dropped** rather than passed to Takaro as an asset id.

## Things that will bite you

- **The two GM gates and the `UserGame.ini` allow-list** (README step 3). Without them every GM command is accepted
  by the broker and silently dropped by the game. The connector's read-back turns that into a visible failure.
- **`PlayerId` in a GM command is the FLS id**, not the Steam id or the character name (`DUNE_GM_PLAYER_ID_KIND`).
- **`server_id` is TEXT** in the schema, and the database *name* follows the server's code branch (`dune_sb_1_6_05_0` since code branch sb-1.6.05.0, build 27415493; `dune_sb_1_6_0_0` from build 27044536; `dune_sb_1_5_20_0` from build 26591491; `dune_sb_1_5_15_0` from build 25936522, `dune_sb_1_5_3_0` before). The director and text-router take it from the image, not from `Database__database`, so an upgrade to a new branch must rename the existing database or they crash-loop on a missing one (the rig's `install.sh dune` does both).
- **Presence is three-state** (`Offline` / `LoggingOut` / `Online`), and a map transfer must not look like a
  disconnect — hence `DUNE_TRANSFER_GRACE_SECONDS`.
- **The chat sender is not ours to choose.** Dune renders it from the AMQP `user_id` of a real player account, so a
  server-sent chat line always shows `[]`. So the sender name goes in the text (`[] Name: message`, global and
  whisper), resolved in `src/dune/chatSender.ts`: `senderNameOverride` → `TAKARO_SENDER_NAME` /
  `TAKARO_SERVER_CHAT_NAME` → no name. The on-screen `ServiceBroadcast` panel is titled with the same name.
- **Takaro modules send explicit JSON `null`** for optional arguments; every handler must tolerate it (`null-args`
  matrix test).
- **Nothing halts the map process** from inside the battlegroup, so `shutdown` needs an operator hook.
- **The map server logs secrets** (the FLS token and the join password are on the command line UE echoes at boot).
  The log tailer redacts before anything leaves the host, starts at end-of-file, and parses nothing.

## Re-verifying

The capability table in README.md is only as good as its evidence. Every row is backed by a Takaro record plus an
independent game-side check (psql, the broker's counters, a map-server log milestone, the plugin's `/health` and
`/events`, or a client screenshot). Do not promote a row on a `success: true` — the read-back exists because GM
commands can be acknowledged and ignored.
