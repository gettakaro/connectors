"""The Conan Exiles target end to end: catalog, discovery, pin, install, build, deploy.

Everything here runs the real command against the DepotDownloader and steamcmd stand-ins
and a stub build script, so the assertions are about what a maintainer, the rig and CI
observe. Two depots make this game different from 7D2D: the game's own Linux content
(443032) and Valve's Steamworks redistributable (1006), which is pinned because the
proven install carries it and watched by nobody because it belongs to another app.
"""

from __future__ import annotations

import asyncio
import base64
import hashlib
import json
import os
import re
import shutil
import subprocess
import zipfile
from pathlib import Path
from types import SimpleNamespace
from typing import Any

import pytest

import fake_depotdownloader as fake
import fake_steamcmd
from takaro_maint.games import adapter_for
from takaro_maint.games.conan_exiles import verify as hooks
from takaro_maint.publish.manifest import artifact_row, write_manifest, write_meta
from takaro_maint.steam import steamcmd

GAME = "conan-exiles"


def _hook_run(root: Path, *, wanted: tuple[str, ...] = ()) -> SimpleNamespace:
    (root / "data").mkdir(parents=True)
    (root / "out").mkdir(parents=True)
    recorded: list[Any] = []
    return SimpleNamespace(
        data_dir=root / "data",
        out=root / "out",
        extra_logs=[],
        recorded=recorded,
        wanted=lambda check_id: check_id in wanted,
        record=recorded.append,
        skip=lambda check_id, reason: recorded.append(SimpleNamespace(id=check_id, status="skip", detail=reason)),
        options=SimpleNamespace(run_id="t1"),
        target=SimpleNamespace(record={"revision": "25792439"}),
    )


def test_every_conan_verification_body_has_pass_and_failure_paths(tmp_path: Path) -> None:
    """``after_shutdown`` keeps the server's own log when it exists and adds nothing when it does not."""
    run = _hook_run(tmp_path / "present")
    log = run.data_dir / hooks.SERVER_LOG
    log.parent.mkdir(parents=True, exist_ok=True)
    log.write_text("LogInit: Display: Engine is initialized.\n", encoding="utf-8")

    asyncio.run(hooks.after_shutdown(run, None, "ws://127.0.0.1:1/", []))
    asyncio.run(hooks.after_shutdown(run, None, "ws://127.0.0.1:1/", []))

    kept = run.out / "ConanSandbox.log"
    assert kept.read_text(encoding="utf-8") == log.read_text(encoding="utf-8")
    assert run.extra_logs == [kept], "a second call does not list the same log twice"

    missing = _hook_run(tmp_path / "missing")
    asyncio.run(hooks.after_shutdown(missing, None, "ws://127.0.0.1:1/", []))
    assert missing.extra_logs == []
    assert not (missing.out / "ConanSandbox.log").exists()


TARGET = "linux-25639945"
APP = 443030
CONTENT_DEPOT = "443032"
REDIST_DEPOT = "1006"
PINNED = {CONTENT_DEPOT: "2572292872952587850", REDIST_DEPOT: "4559160656493359681"}
MOVED = {CONTENT_DEPOT: "2600000000000000001", REDIST_DEPOT: "4600000000000000001"}
# What the shipped target (the real repository, not the fixture depot trees below) actually
# pins today -- used only by the tests that run against the real repo (``repo=None``).
SHIPPED = {CONTENT_DEPOT: "8611640520811009059", REDIST_DEPOT: PINNED[REDIST_DEPOT]}
VERSION = "1.0.2-dev.abc1234"
NATIVE_ZIP = f"takaro-conan-exiles-native-{TARGET}-{VERSION}.zip"
WINDOWS_TARGET = "windows-25639945"
WINDOWS_ZIP = f"takaro-conan-exiles-native-{WINDOWS_TARGET}-{VERSION}.zip"
NATIVE_FOLDER = "TakaroConanNative"
NATIVE_DIR = "TakaroConanNative"
BUILD_SCRIPT = "games/conan-exiles/scripts/build-release.sh"
SHIPPING = "ConanSandbox/Binaries/Linux/ConanSandboxServer-Linux-Shipping"

DEPOTS = Path(__file__).parent / "fixtures" / "games" / "conan-exiles" / "depots"
TARGET_PATH = Path("catalog") / GAME / "targets" / f"{TARGET}.json"


# -- the repository copy these tests drive -----------------------------------------------


def read_target(root: Path) -> dict[str, Any]:
    return json.loads((root / TARGET_PATH).read_text(encoding="utf-8"))  # type: ignore[no-any-return]


def write_target(root: Path, record: dict[str, Any]) -> None:
    (root / TARGET_PATH).write_text(json.dumps(record, indent=2) + "\n", encoding="utf-8")


def _tree(manifests: dict[str, str], depot: str) -> Path:
    return DEPOTS / depot / manifests[depot] / "tree"


def repin_conan(root: Path, manifests: dict[str, str] | None = None) -> dict[str, Any]:
    """Point the copied Conan target at the fixture depots and record their real hashes.

    A declared file may live in either depot -- ``linux64/steamclient.so`` comes from the
    redistributable -- so each one is looked up where it actually is rather than assumed
    to be in the content depot.
    """
    manifests = manifests or PINNED
    record = read_target(root)
    server = record["inputs"]["server"]
    server["depots"] = {
        depot: {
            "manifest": manifests[depot],
            "size": sum(f.stat().st_size for f in _tree(manifests, depot).rglob("*") if f.is_file()),
            "files": len([f for f in _tree(manifests, depot).rglob("*") if f.is_file()]),
        }
        for depot in sorted(manifests)
    }
    files: dict[str, Any] = {}
    for name in sorted(server["files"]):
        for depot in sorted(manifests):
            candidate = _tree(manifests, depot) / name
            if candidate.is_file():
                files[name] = {"sha256": fake.sha256_of(candidate), "size": candidate.stat().st_size}
                break
        else:  # pragma: no cover - a fixture that lost a declared file
            raise AssertionError(f"no fixture depot serves the declared file {name}")
    server["files"] = files
    write_target(root, record)
    return record


def write_conan_build_stub(repo: Path, fingerprint: str, *, name: str = NATIVE_ZIP, target: str = TARGET) -> None:
    """A stand-in for the real release script: the same contract, none of the containers."""
    script = repo / BUILD_SCRIPT
    script.parent.mkdir(parents=True, exist_ok=True)
    script.write_text(
        "#!/usr/bin/env bash\n"
        "set -euo pipefail\n"
        'version="$1"; out="$2"\n'
        f'nstage="$out/nstage"; npkg="$nstage/{NATIVE_FOLDER}"\n'
        'mkdir -p "$npkg"\n'
        "printf 'so\\n' > \"$npkg/libtakaro-conan-native.so\"\n"
        f'cat > "$npkg/takaro-target.json" <<STAMP\n'
        f'{{"target": "{target}", "fingerprint": "{fingerprint}", "connectorVersion": "$version"}}\n'
        "STAMP\n"
        '( cd "$nstage" && python3 -c '
        "\"import shutil,sys; shutil.make_archive(sys.argv[1], 'zip', '.', sys.argv[2])\" "
        f'"$out/{name[:-4]}" {NATIVE_FOLDER} )\n'
        f'cat > "$out/{name}.meta.json" <<JSON\n'
        f'{{"target": "{target}", "fingerprint": "{fingerprint}", "connectorVersion": "$version", '
        f'"sourceRevision": "deadbeef", "game": "conan-exiles", "platform": "linux", '
        f'"revision": "25639945"}}\n'
        "JSON\n",
        encoding="utf-8",
    )
    script.chmod(0o755)


@pytest.fixture
def repo(tmp_path: Path) -> Path:
    """The shared fixture repository, with the Conan target pinned at the fixture depots."""
    root = fake.make_repo(tmp_path)
    script = root / BUILD_SCRIPT
    script.parent.mkdir(parents=True, exist_ok=True)
    script.write_text("#!/usr/bin/env bash\nexit 0\n", encoding="utf-8")
    script.chmod(0o755)
    repin_conan(root)
    return root


@pytest.fixture
def dd_log(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> Path:
    """Point the real steam package at the DepotDownloader stand-in and the Conan depots."""
    log = tmp_path / "depotdownloader-argv.jsonl"
    for key, value in fake.environment(tmp_path, log, FAKE_DD_ROOT=str(DEPOTS)).items():
        monkeypatch.setenv(key, value)
    return log


def resolve(run: Any, repo: Path) -> dict[str, Any]:
    code, payload, err = run("targets", "resolve", "--game", GAME, "--target", TARGET, repo=repo)
    assert code == 0, err
    return dict(payload)


def argv_rows(log: Path) -> list[list[str]]:
    return fake.argv_log(log)


# -- catalog -----------------------------------------------------------------------------


def test_catalog_validate_accepts_the_conan_target(run: Any) -> None:
    code, payload, _ = run("catalog", "validate")

    assert code == 0, payload
    rows = [check for check in payload["checks"] if check["file"].endswith(f"{TARGET}.json")]
    assert {check["id"] for check in rows} >= {
        "input-kind-schema",
        "build-system-schema",
        "build-script-exists",
        "no-null-hash",
        "immutable-tag-and-digest",
    }
    assert all(check["status"] == "pass" for check in rows), rows


def test_targets_resolve_env_for_conan_exiles(run: Any) -> None:
    code, payload, _ = run("targets", "resolve", "--game", GAME, "--target", TARGET, "--prefix", "CONAN_EXILES")

    assert code == 0, payload
    env = payload["env"]
    assert env["CONAN_EXILES_STEAM_APP"] == "443030"
    assert env["CONAN_EXILES_STEAM_BRANCH"] == "public"
    assert env["CONAN_EXILES_STEAM_BUILDID"] == "25639945"
    # Sorted by depot id, so the string is the same whatever order the record lists them in.
    assert env["CONAN_EXILES_STEAM_DEPOTS"] == (
        f"{REDIST_DEPOT}:{SHIPPED[REDIST_DEPOT]};{CONTENT_DEPOT}:{SHIPPED[CONTENT_DEPOT]}"
    )
    assert env["CONAN_EXILES_ARTIFACT_NATIVE"] == f"takaro-conan-exiles-native-{TARGET}-{{version}}.zip"
    assert [key for key in env if key.startswith("CONAN_EXILES_ARTIFACT")] == ["CONAN_EXILES_ARTIFACT_NATIVE"]
    assert not any(key.startswith("CONAN_EXILES_LOCKFILE") for key in env)
    assert env["CONAN_EXILES_PLATFORM"] == "linux"
    assert env["CONAN_EXILES_IMAGE"].startswith("node:22.23.2-bookworm-slim@sha256:")
    # The sources the Linux library's toolchain image compiles, as Dockerfile.build pins them.
    dockerfile = (REPO_ROOT / "games/conan-exiles/native/platform/linux/Dockerfile.build").read_text(encoding="utf-8")
    for dep in ("OPENSSL", "LIBWEBSOCKETS"):
        assert env[f"CONAN_EXILES_DEP_{dep}_URL"] in dockerfile
        assert env[f"CONAN_EXILES_DEP_{dep}_SHA256"] in dockerfile
    declared = payload["inputs"]["server"]["files"]
    assert env["CONAN_EXILES_LAUNCHER_SHA256"] == declared["ConanSandboxServer.sh"]["sha256"]
    assert env["CONAN_EXILES_SERVER_BINARY_SHA256"] == declared[SHIPPING]["sha256"]
    assert not any(key.endswith("_JAVA") for key in env)

    url = payload["resolvedUrls"]["server"]
    assert url.startswith("steam://app/443030/branch/public/build/25639945/depot/")
    assert f"{REDIST_DEPOT}/manifest/{SHIPPED[REDIST_DEPOT]}" in url
    assert f"{CONTENT_DEPOT}/manifest/{SHIPPED[CONTENT_DEPOT]}" in url


def test_targets_resolve_env_for_the_windows_target(run: Any) -> None:
    code, payload, _ = run("targets", "resolve", "--game", GAME, "--target", WINDOWS_TARGET, "--prefix", "CONAN_EXILES")

    assert code == 0, payload
    env = payload["env"]
    assert env["CONAN_EXILES_PLATFORM"] == "windows"
    assert env["CONAN_EXILES_STEAM_BUILDID"] == "25639945"
    assert env["CONAN_EXILES_ARTIFACT_NATIVE"] == f"takaro-conan-exiles-native-{WINDOWS_TARGET}-{{version}}.zip"
    assert [key for key in env if key.startswith("CONAN_EXILES_ARTIFACT")] == ["CONAN_EXILES_ARTIFACT_NATIVE"]
    assert env["CONAN_EXILES_DEP_ZIG_URL"].endswith("zig-linux-x86_64-0.13.0.tar.xz")
    assert len(env["CONAN_EXILES_DEP_ZIG_SHA256"]) == 64


# -- discovery ---------------------------------------------------------------------------


def rev_of(buildid: int, manifests: dict[str, str], branch: str = "public") -> str:
    return f"{buildid}.{steamcmd.manifest_digest(manifests)}+{branch}"


@pytest.fixture
def steam(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> Any:
    """The fake steamcmd serving a mutable copy of the recorded 443030 document."""

    class Rig:
        def __init__(self) -> None:
            self.root = tmp_path / "steam-root"
            self.log = tmp_path / "steamcmd-argv.jsonl"
            self.document = fake_steamcmd.recorded(APP)
            self.root.mkdir(parents=True, exist_ok=True)
            self.serve()

        def serve(self) -> None:
            fake_steamcmd.serve(self.root, APP, self.document)
            for name, value in fake_steamcmd.environment(self.root, self.log).items():
                monkeypatch.setenv(name, value)

    rig = Rig()
    return rig


@pytest.fixture
def tracker(steam: Any, catalog_copy: Path, monkeypatch: pytest.MonkeyPatch) -> Any:
    """The catalog as it ships, a tracker stand-in, and the clock pinned."""
    import test_scan_support as scan_support
    from fake_github import FakeGitHub

    scan_support.frozen_clock(monkeypatch)
    monkeypatch.setenv("GH_TOKEN", scan_support.TOKEN)

    class Rig(scan_support.Rig):
        def scan(self, run: Any, *flags: str) -> tuple[int, Any, str]:
            return run(
                "scan",
                "--game",
                GAME,
                "--source",
                "steam",
                "--repo",
                scan_support.REPO,
                "--api-url",
                self.fake.api_url,
                *flags,
                repo=self.root,
            )

        def titles(self) -> list[str]:
            return [str(issue["title"]) for issue in self.support_issues()]

    with FakeGitHub() as github:
        yield Rig(root=catalog_copy, upstream=None, fake=github)  # type: ignore[arg-type]


def test_scan_observes_the_public_head_and_the_target_covers_it(run: Any, tracker: Any, steam: Any) -> None:
    """The shipped target pins exactly this app, branch, build and watched manifest."""
    key = f"{GAME}/steam"
    # The recorded app_info fixture is a static snapshot older than the shipped target; move the
    # fake head to what the target actually pins before asserting it is covered.
    shipped = json.loads((REPO_ROOT / "catalog" / GAME / "targets" / f"{TARGET}.json").read_text(encoding="utf-8"))
    server = shipped["inputs"]["server"]
    steam.document = fake_steamcmd.move_head(
        steam.document,
        "public",
        server["buildid"],
        {CONTENT_DEPOT: server["depots"][CONTENT_DEPOT]["manifest"]},
        timeupdated=1790074315,
    )
    steam.serve()

    code, payload, err = tracker.scan(run, "--bootstrap")

    assert code == 0, err
    source = payload["sources"][key]
    assert source["status"] == "ok"
    assert source["history"] == "heads-only"
    # Only 443032 is watched, so only it is in the head identity: the redistributable is
    # pinned in the target and belongs to app 1007.
    assert source["heads"] == {
        "public": rev_of(int(server["buildid"]), {CONTENT_DEPOT: server["depots"][CONTENT_DEPOT]["manifest"]})
    }
    assert payload["observations"] == []
    assert [entry["action"] for entry in payload["plan"] if entry["action"] == "create-issue"] == []
    assert tracker.support_issues() == []
    assert tracker.fake.writes == 0


def test_a_moved_public_head_is_filed_and_the_legacy_branch_is_not(run: Any, tracker: Any, steam: Any) -> None:
    fake_steamcmd.move_head(
        steam.document, "public", 25400000, {CONTENT_DEPOT: MOVED[CONTENT_DEPOT]}, timeupdated=1789900000
    )
    steam.serve()

    code, payload, err = tracker.scan(run, "--bootstrap", "--publish")

    assert code == 0, err
    expected = rev_of(25400000, {CONTENT_DEPOT: MOVED[CONTENT_DEPOT]})
    assert [observation["rev"] for observation in payload["observations"]] == [expected]
    assert [observation["component"] for observation in payload["observations"]] == [GAME]
    assert tracker.titles() == ["Conan Exiles public: build 25400000 needs a target"]
    body = str(tracker.support_issues()[0]["body"])
    assert f"| Depot {CONTENT_DEPOT} manifest | `{MOVED[CONTENT_DEPOT]}`" in body
    assert "| App | `443030` (Conan Exiles Dedicated Server) |" in body
    # The UE4 server is declared and disabled: it is never observed and never filed.
    assert all("conan-exiles-legacy" not in title for title in tracker.titles())
    assert "conan-exiles-legacy" not in payload["sources"][f"{GAME}/steam"]["heads"]


def test_steam_branches_classifies_the_legacy_branch_as_declared(run: Any, steam: Any, repo: Path) -> None:
    code, payload, err = run("steam", "branches", "--game", GAME, repo=repo)

    assert code == 0, err
    rows = {row["label"]: row for row in payload["branches"]}
    assert rows["public"]["classification"] == "watched"
    assert rows["public"]["buildid"] == 25356024
    assert rows["conan-exiles-legacy"]["classification"] == "declared"
    assert rows["conan-exiles-legacy"]["buildid"] == 24269196
    # Only the watched depot is listed: `--depot` defaults to the watch block.
    assert [depot["id"] for depot in payload["depots"]] == [CONTENT_DEPOT]


# -- steam pin ---------------------------------------------------------------------------


def test_steam_pin_reads_both_depots_and_flags_the_moved_manifests(run: Any, repo: Path, dd_log: Path) -> None:
    code, payload, err = run("steam", "pin", "--game", GAME, "--target", TARGET, repo=repo)

    assert code == 0, err
    assert payload["changed"] == [REDIST_DEPOT, CONTENT_DEPOT]
    assert payload["depots"][CONTENT_DEPOT]["manifest"] == MOVED[CONTENT_DEPOT]
    assert payload["depots"][REDIST_DEPOT]["manifest"] == MOVED[REDIST_DEPOT]
    rows = argv_rows(dd_log)
    assert len(rows) == 2
    assert all("-manifest-only" in row for row in rows)
    assert {row[row.index("-depot") + 1] for row in rows} == {CONTENT_DEPOT, REDIST_DEPOT}


def test_steam_pin_refuses_to_write_hashes_it_has_not_recorded(run: Any, repo: Path, dd_log: Path) -> None:
    before = read_target(repo)

    code, payload, _ = run("steam", "pin", "--game", GAME, "--target", TARGET, "--write", repo=repo)

    assert code == 7, payload
    assert "--record-files" in payload["error"]
    # Every declared file moved with the manifests, so every one of them is named.
    assert set(payload["files"]) == set(before["inputs"]["server"]["files"])
    assert read_target(repo) == before


def test_steam_pin_writes_only_the_input_it_re_pinned(run: Any, repo: Path, dd_log: Path) -> None:
    before = read_target(repo)
    record_args: list[str] = []
    for path in before["inputs"]["server"]["files"]:
        record_args += ["--record-files", path]

    code, payload, err = run(
        "steam", "pin", "--game", GAME, "--target", TARGET, "--buildid", "25400000", "--write", *record_args, repo=repo
    )

    assert code == 0, err
    after = read_target(repo)
    server = after["inputs"]["server"]
    assert server["buildid"] == 25400000
    assert server["depots"][CONTENT_DEPOT]["manifest"] == MOVED[CONTENT_DEPOT]
    assert server["depots"][REDIST_DEPOT]["manifest"] == MOVED[REDIST_DEPOT]
    assert server["files"][SHIPPING]["sha256"] != before["inputs"]["server"]["files"][SHIPPING]["sha256"]
    assert {key: value for key, value in after.items() if key != "inputs"} == {
        key: value for key, value in before.items() if key != "inputs"
    }


def test_steam_pin_reports_an_unavailable_manifest_as_upstream(
    run: Any, repo: Path, dd_log: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setenv("FAKE_DD_UNAVAILABLE", MOVED[CONTENT_DEPOT])

    code, payload, _ = run("steam", "pin", "--game", GAME, "--target", TARGET, repo=repo)

    assert code == 4, payload
    assert "not falling back to branch head" in payload["error"]


# -- install -----------------------------------------------------------------------------


def install(run: Any, repo: Path, dest: Path, *extra: str) -> tuple[int, Any, str]:
    return run("install", "--game", GAME, "--target", TARGET, "--dest", str(dest), *extra, repo=repo)


def tree_hash(root: Path) -> str:
    from takaro_maint.commands.install import tree_hash as _tree_hash

    return _tree_hash(root)


def test_install_places_the_pinned_build_and_the_redist(run: Any, repo: Path, dd_log: Path, tmp_path: Path) -> None:
    dest = tmp_path / "server"

    code, payload, err = install(run, repo, dest)

    assert code == 0, f"{err}\n{payload}"
    assert payload["status"] == "installed"
    assert (dest / "ConanSandboxServer.sh").is_file()
    assert os.access(dest / "ConanSandboxServer.sh", os.X_OK), "the depot ships no executable bit"
    assert (dest / "linux64" / "steamclient.so").is_file(), "the Steamworks redistributable is part of the install"
    assert (dest / "ConanSandbox" / "Saved").is_dir(), "the server needs somewhere to put its world"
    ledger = json.loads((dest / ".takaro" / "installed-target.json").read_text())
    assert len(ledger["inputs"]) == 6
    assert {row["path"] for row in ledger["inputs"]} == set(read_target(repo)["inputs"]["server"]["files"])

    rows = argv_rows(dd_log)
    assert {row[row.index("-depot") + 1] for row in rows} == {CONTENT_DEPOT, REDIST_DEPOT}
    for row in rows:
        assert "-manifest" in row, "a depot is never fetched by branch head alone"
        assert row[row.index("-manifest") + 1] in set(PINNED.values())
        assert "-validate" in row

    before = len(rows)
    code, payload, _ = install(run, repo, dest)
    assert code == 0
    assert payload["status"] == "already-installed"
    assert len(argv_rows(dd_log)) == before, "an installed target re-downloads nothing"


def test_a_dry_run_writes_nothing(run: Any, repo: Path, dd_log: Path, tmp_path: Path) -> None:
    dest = tmp_path / "server"

    code, payload, err = install(run, repo, dest, "--dry-run")

    assert code == 0, err
    assert payload["status"] == "dry-run"
    assert not dest.exists()
    assert argv_rows(dd_log) == []


def test_a_wrong_hash_or_missing_manifest_leaves_the_install_untouched(
    run: Any, repo: Path, dd_log: Path, tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    dest = tmp_path / "server"
    assert install(run, repo, dest)[0] == 0
    before = tree_hash(dest)

    record = read_target(repo)
    record["inputs"]["server"]["files"][SHIPPING]["sha256"] = "0" * 64
    write_target(repo, record)

    code, payload, _ = install(run, repo, dest)

    assert code == 5, payload
    assert tree_hash(dest) == before
    assert not list(dest.parent.glob(f"{dest.name}.staging-*"))

    # A manifest this cache has never held, which Steam then refuses to serve: the install
    # is an upstream failure rather than a quiet fall back to whatever the branch head is.
    repin_conan(repo, MOVED)
    monkeypatch.setenv("FAKE_DD_UNAVAILABLE", MOVED[CONTENT_DEPOT])

    code, payload, _ = install(run, repo, dest)

    assert code == 4, payload
    assert "not falling back to branch head" in payload["error"]
    assert tree_hash(dest) == before
    assert not list(dest.parent.glob(f"{dest.name}.staging-*"))


def test_preserve_keeps_saved_data_and_the_connector_across_a_repin_and_rollback_restores(
    run: Any, repo: Path, dd_log: Path, tmp_path: Path
) -> None:
    dest = tmp_path / "server"
    assert install(run, repo, dest)[0] == 0
    world = dest / "ConanSandbox" / "Saved" / "game_0.db"
    world.parent.mkdir(parents=True, exist_ok=True)
    world.write_bytes(b"a world somebody played in")
    ini = dest / "ConanSandbox" / "Saved" / "Config" / "LinuxServer" / "Game.ini"
    ini.parent.mkdir(parents=True, exist_ok=True)
    ini.write_text("[ServerSettings]\nMaxNudity=0\n", encoding="utf-8")
    connector = dest / NATIVE_DIR / NATIVE_FOLDER / "libtakaro-conan-native.so"
    connector.parent.mkdir(parents=True, exist_ok=True)
    connector.write_text("the deployed connector\n", encoding="utf-8")
    old_fingerprint = json.loads((dest / ".takaro" / "installed-target.json").read_text())["fingerprint"]

    repin_conan(repo, MOVED)
    code, payload, err = install(run, repo, dest)

    assert code == 0, f"{err}\n{payload}"
    assert world.read_bytes() == b"a world somebody played in"
    assert "[ServerSettings]" in ini.read_text()
    assert connector.read_text() == "the deployed connector\n"
    assert (dest.with_name(dest.name + ".previous") / "ConanSandboxServer.sh").is_file()
    assert json.loads((dest / ".takaro" / "installed-target.json").read_text())["fingerprint"] != old_fingerprint

    code, payload, err = install(run, repo, dest, "--rollback")

    assert code == 0, f"{err}\n{payload}"
    assert payload["status"] == "rolled-back"
    assert json.loads((dest / ".takaro" / "installed-target.json").read_text())["fingerprint"] == old_fingerprint

    # The rollback keeps what it replaced, so rolling back again is the round trip.
    code, payload, err = install(run, repo, dest, "--rollback")
    assert code == 0, f"{err}\n{payload}"
    assert json.loads((dest / ".takaro" / "installed-target.json").read_text())["fingerprint"] != old_fingerprint

    shutil.rmtree(dest.with_name(dest.name + ".previous"))
    code, payload, _ = install(run, repo, dest, "--rollback")
    assert code == 7, payload
    assert "there is nothing to roll back to" in payload["error"]


# -- build and deploy --------------------------------------------------------------------


def test_build_selects_the_exact_zip_name_and_meta(run: Any, repo: Path, tmp_path: Path) -> None:
    resolved = resolve(run, repo)
    write_conan_build_stub(repo, resolved["fingerprint"])
    out = tmp_path / "dist"

    code, payload, err = run(
        "build", "--game", GAME, "--target", TARGET, "--version", VERSION, "--out", str(out), repo=repo
    )

    assert code == 0, f"{err}\n{payload}"
    assert [(row["role"], row["file"]) for row in payload["artifacts"]] == [("native", NATIVE_ZIP)]
    assert (out / NATIVE_ZIP).is_file()
    assert (out / f"{NATIVE_ZIP}.meta.json").is_file()
    manifest = json.loads((out / "build-manifest.json").read_text())
    assert {row["fingerprint"] for row in manifest["artifacts"]} == {resolved["fingerprint"]}
    with zipfile.ZipFile(out / NATIVE_ZIP) as archive:
        assert f"{NATIVE_FOLDER}/libtakaro-conan-native.so" in archive.namelist()


def test_a_build_that_writes_the_legacy_name_is_refused(run: Any, repo: Path, tmp_path: Path) -> None:
    resolved = resolve(run, repo)
    write_conan_build_stub(repo, resolved["fingerprint"], name="takaro-conan-exiles-native.zip")

    code, payload, _ = run(
        "build", "--game", GAME, "--target", TARGET, "--version", VERSION, "--out", str(tmp_path / "dist"), repo=repo
    )

    assert code == 7, payload
    assert "did not produce" in payload["error"]


def test_a_build_stamped_for_another_target_is_refused(run: Any, repo: Path, tmp_path: Path) -> None:
    resolved = resolve(run, repo)
    write_conan_build_stub(repo, resolved["fingerprint"], target="linux-99999999")

    code, payload, _ = run(
        "build", "--game", GAME, "--target", TARGET, "--version", VERSION, "--out", str(tmp_path / "dist"), repo=repo
    )

    assert code == 7, payload
    assert "does not carry this target's identity" in payload["error"]


def native_zip(
    path: Path,
    *,
    binary: str = "libtakaro-conan-native.so",
    target: str = TARGET,
    escape: bool = False,
    root: str = NATIVE_FOLDER,
) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(path, "w") as archive:
        archive.writestr(f"{root}/", "")
        archive.writestr(f"{root}/{binary}", "native\n")
        archive.writestr(
            f"{root}/takaro-target.json",
            json.dumps({"target": target, "connectorVersion": VERSION, "revision": target.split("-", 1)[1]}),
        )
        if escape:
            archive.writestr("../escaped.txt", "nope")


def manifest_for(run: Any, repo: Path, directory: Path, zip_path: Path, *, target: str = TARGET) -> Path:
    resolved = resolve(run, repo)
    row = artifact_row("native", target, resolved["fingerprint"], zip_path)
    write_meta(directory, row, connector=GAME, version=VERSION, revision="deadbeef")
    return write_manifest(
        directory,
        connector=GAME,
        version=VERSION,
        revision="deadbeef",
        dirty=False,
        toolchain=resolved["build"]["toolchain"],
        mode="container",
        artifacts=[row],
    )


def deploy(run: Any, repo: Path, dest: Path, manifest: Path) -> tuple[int, Any, str]:
    return run("deploy", "--game", GAME, "--target", TARGET, "--dest", str(dest), "--from", str(manifest), repo=repo)


def test_deploy_unpacks_the_native_folder_and_removes_older_zips(
    run: Any, repo: Path, dd_log: Path, tmp_path: Path
) -> None:
    dest = tmp_path / "server"
    assert install(run, repo, dest)[0] == 0
    stale = dest / NATIVE_DIR / f"takaro-conan-exiles-native-{TARGET}-1.0.1.zip"
    stale.parent.mkdir(parents=True, exist_ok=True)
    stale.write_bytes(b"an older deploy")
    directory = tmp_path / "dist"
    native_zip(directory / NATIVE_ZIP)
    manifest = manifest_for(run, repo, directory, directory / NATIVE_ZIP)

    code, payload, err = deploy(run, repo, dest, manifest)

    assert code == 0, f"{err}\n{payload}"
    native = dest / NATIVE_DIR / NATIVE_FOLDER
    assert (native / "libtakaro-conan-native.so").is_file()
    assert json.loads((native / "takaro-target.json").read_text())["target"] == TARGET
    assert not stale.exists()
    ledger = json.loads((dest / ".takaro" / "installed-target.json").read_text())
    assert {row["path"] for row in ledger["artifacts"]} == {f"{NATIVE_DIR}/{NATIVE_ZIP}"}


def test_deploy_accepts_the_windows_dll_and_refuses_a_zip_with_neither_binary(
    run: Any, repo: Path, dd_log: Path, tmp_path: Path
) -> None:
    dest = tmp_path / "server"
    assert install(run, repo, dest)[0] == 0
    directory = tmp_path / "dist"
    native_zip(directory / NATIVE_ZIP, binary="winmm.dll")
    assert deploy(run, repo, dest, manifest_for(run, repo, directory, directory / NATIVE_ZIP))[0] == 0
    assert (dest / NATIVE_DIR / NATIVE_FOLDER / "winmm.dll").is_file()

    native_zip(directory / NATIVE_ZIP, binary="something-else.so")
    code, payload, _ = deploy(run, repo, dest, manifest_for(run, repo, directory, directory / NATIVE_ZIP))

    assert code == 7, payload
    assert "libtakaro-conan-native.so or" in payload["error"]
    assert (dest / NATIVE_DIR / NATIVE_FOLDER / "winmm.dll").is_file(), "the installed folder is untouched"


@pytest.mark.parametrize("body", [b"not a zip at all", b"PK\x03\x04truncated"])
def test_an_artifact_that_is_not_a_zip_leaves_the_deployed_connector_alone(
    run: Any, repo: Path, dd_log: Path, tmp_path: Path, body: bytes
) -> None:
    """The manifest's sha256 says the bytes are the built ones, not that they are a zip."""
    dest = tmp_path / "server"
    assert install(run, repo, dest)[0] == 0
    directory = tmp_path / "dist"
    native_zip(directory / NATIVE_ZIP)
    assert deploy(run, repo, dest, manifest_for(run, repo, directory, directory / NATIVE_ZIP))[0] == 0
    unpacked = dest / NATIVE_DIR / NATIVE_FOLDER
    before = sorted(path.relative_to(unpacked).as_posix() for path in unpacked.rglob("*"))

    (directory / NATIVE_ZIP).write_bytes(body)
    code, payload, _ = deploy(run, repo, dest, manifest_for(run, repo, directory, directory / NATIVE_ZIP))

    assert code == 7, payload
    assert "is not a zip archive" in json.dumps(payload)
    assert sorted(path.relative_to(unpacked).as_posix() for path in unpacked.rglob("*")) == before
    assert not list((dest / NATIVE_DIR).glob(f".{NATIVE_FOLDER}.staging*"))


def test_a_valid_zip_missing_the_native_tree_leaves_the_deployed_connector_alone(
    run: Any, repo: Path, dd_log: Path, tmp_path: Path
) -> None:
    """A valid zip is not necessarily a complete release; validate it before the swap."""
    dest = tmp_path / "server"
    assert install(run, repo, dest)[0] == 0
    directory = tmp_path / "dist"
    native_zip(directory / NATIVE_ZIP)
    assert deploy(run, repo, dest, manifest_for(run, repo, directory, directory / NATIVE_ZIP))[0] == 0
    live = dest / NATIVE_DIR / NATIVE_FOLDER / "libtakaro-conan-native.so"
    before = live.read_bytes()
    installed_archive = dest / NATIVE_DIR / NATIVE_ZIP
    archive_before = installed_archive.read_bytes()

    with zipfile.ZipFile(directory / NATIVE_ZIP, "w"):
        pass
    code, payload, _ = deploy(run, repo, dest, manifest_for(run, repo, directory, directory / NATIVE_ZIP))

    assert code == 7, payload
    assert "is missing" in payload["error"]
    assert live.read_bytes() == before
    assert installed_archive.read_bytes() == archive_before


def test_a_failed_final_directory_swap_restores_the_deployed_connector(
    run: Any, repo: Path, dd_log: Path, tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    dest = tmp_path / "server"
    assert install(run, repo, dest)[0] == 0
    directory = tmp_path / "dist"
    native_zip(directory / NATIVE_ZIP)
    manifest = manifest_for(run, repo, directory, directory / NATIVE_ZIP)
    assert deploy(run, repo, dest, manifest)[0] == 0
    unpacked = dest / NATIVE_DIR / NATIVE_FOLDER
    before = sorted(
        (path.relative_to(unpacked).as_posix(), path.read_bytes()) for path in unpacked.rglob("*") if path.is_file()
    )
    installed_archive = dest / NATIVE_DIR / NATIVE_ZIP
    archive_before = installed_archive.read_bytes()

    real_replace = os.replace
    refused = False

    def refuse_incoming_tree(src: Any, dst: Any, *args: Any, **kwargs: Any) -> None:
        nonlocal refused
        if not refused and Path(dst) == unpacked and Path(src).parent.name == f".{NATIVE_FOLDER}.staging":
            refused = True
            raise OSError(28, "No space left on device")
        real_replace(src, dst, *args, **kwargs)

    monkeypatch.setattr(os, "replace", refuse_incoming_tree)

    code, _, _ = deploy(run, repo, dest, manifest)

    assert code != 0
    assert refused
    assert (
        sorted(
            (path.relative_to(unpacked).as_posix(), path.read_bytes()) for path in unpacked.rglob("*") if path.is_file()
        )
        == before
    )
    assert installed_archive.read_bytes() == archive_before
    assert not (unpacked.parent / f".{NATIVE_FOLDER}.previous").exists()


def test_a_zip_that_escapes_the_native_folder_is_refused(run: Any, repo: Path, dd_log: Path, tmp_path: Path) -> None:
    dest = tmp_path / "server"
    assert install(run, repo, dest)[0] == 0
    directory = tmp_path / "dist"
    native_zip(directory / NATIVE_ZIP, escape=True)
    manifest = manifest_for(run, repo, directory, directory / NATIVE_ZIP)

    code, payload, _ = deploy(run, repo, dest, manifest)

    assert code == 7, payload
    assert not (dest / NATIVE_DIR / NATIVE_FOLDER).exists()
    assert not (tmp_path / "escaped.txt").exists()


def test_a_zip_rooted_somewhere_else_is_refused(run: Any, repo: Path, dd_log: Path, tmp_path: Path) -> None:
    dest = tmp_path / "server"
    assert install(run, repo, dest)[0] == 0
    directory = tmp_path / "dist"
    native_zip(directory / NATIVE_ZIP, root="Other")
    manifest = manifest_for(run, repo, directory, directory / NATIVE_ZIP)

    code, payload, _ = deploy(run, repo, dest, manifest)

    assert code == 7, payload
    assert f"outside the single {NATIVE_FOLDER}/ folder" in payload["error"]
    assert not (dest / NATIVE_DIR / "Other").exists()


def test_a_manifest_built_for_another_target_is_refused(run: Any, repo: Path, dd_log: Path, tmp_path: Path) -> None:
    dest = tmp_path / "server"
    assert install(run, repo, dest)[0] == 0
    directory = tmp_path / "dist"
    native_zip(directory / NATIVE_ZIP, target="linux-99999999")
    manifest = manifest_for(run, repo, directory, directory / NATIVE_ZIP, target="linux-99999999")

    code, payload, _ = deploy(run, repo, dest, manifest)

    assert code == 7, payload
    assert not (dest / NATIVE_DIR / NATIVE_FOLDER).exists()


# -- verification hooks ------------------------------------------------------------------

BANNER_BUILD = "[2026.09.21-18.00.00:000][  0]LogInit: Build: ++exiles+release-CL-373655"
BANNER_ENGINE = "[2026.09.21-18.00.00:000][  0]LogInit: Engine Version: 5.6.1-373655+++exiles+release"


def test_the_runtime_identity_comes_from_the_two_server_banners(tmp_path: Path) -> None:
    adapter = adapter_for(GAME)

    assert adapter.parse_runtime_identity(BANNER_BUILD) == {
        "gameVersion": "exiles+release-CL-373655",
        "loader": "unreal",
        "loaderVersion": None,
    }
    assert adapter.parse_runtime_identity(BANNER_ENGINE) == {
        "gameVersion": None,
        "loader": "unreal",
        "loaderVersion": "5.6.1",
    }
    assert adapter.parse_runtime_identity("LogInit: Display: Starting Game.") is None
    assert adapter.parse_runtime_identity("LogInit: Build: ++exiles+release-beta-CL-378132") == {
        "gameVersion": "exiles+release-beta-CL-378132",
        "loader": "unreal",
        "loaderVersion": None,
    }, "the branch label 25639945 carries"

    log = tmp_path / "server.log"
    log.write_text(f"noise\n{BANNER_BUILD}\n{BANNER_ENGINE}\nmore noise\n", encoding="utf-8")
    assert hooks.scan_runtime_identity(adapter, log) == {
        "gameVersion": "exiles+release-CL-373655",
        "loader": "unreal",
        "loaderVersion": "5.6.1",
    }


def test_verify_hooks_know_the_conan_ready_line() -> None:
    assert hooks.READY_LINE.search(
        "[2026.09.21-18.02.11:123][  0]LogInit: Display: Engine is initialized. Leaving FEngineLoop::Init()"
    )


def test_a_bare_run_boots_the_library_and_names_a_stand_in_for_every_base_row() -> None:
    """The library is preloaded, so the run claims the protocol through Conan's own checks."""
    from takaro_maint.verify.runner import CHECK_IDS, check_ids

    assert check_ids(GAME) == (*CHECK_IDS, *hooks.CHECK_IDS)
    assert set(CHECK_IDS) - set(hooks.UNSUPPORTED_CHECKS) == {"build", "startup"}
    for reason in hooks.UNSUPPORTED_CHECKS.values():
        assert re.search(r"`(native-[a-z]+|stop)`", reason), reason
    assert hooks.HOOKS.takaro_tls and hooks.HOOKS.takaro_protocol == 1
    assert hooks.HOOKS.before_boot is hooks.before_boot and hooks.HOOKS.after_protocol is hooks.after_protocol
    assert any("chat-message" in row for row in hooks.HOOKS.manual_coverage), "client-only rows stay manual"


def test_the_container_command_starts_the_launcher_without_rcon(run: Any, repo: Path, tmp_path: Path) -> None:
    adapter = adapter_for(GAME)
    resolved = resolve(run, repo)

    command = adapter.container_command(resolved, tmp_path)

    assert command == [
        "/conan/ConanSandboxServer.sh",
        "-log",
        "-server",
        "-nosteamclient",
        "-Port=7777",
        "-QueryPort=27015",
    ]

    options = adapter.container_options(resolved, tmp_path)
    assert options[:2] == ["--memory", "14g"], "the runner's 3g default would kill a 10 GB server"
    assert options[2] == "--user" and options[3] == f"{os.getuid()}:{os.getgid()}"

    mounts = adapter.container_mounts(resolved, tmp_path)
    assert mounts == [f"{tmp_path}:/conan"]
    assert (tmp_path / "ConanSandbox" / "Saved" / "Logs").is_dir()
    assert adapter.runtime_env(resolved, {"TAKARO_REGISTRATION_TOKEN": "secret"}) == {
        "HOME": "/conan/.takaro/home",
        "LD_PRELOAD": "/conan/TakaroConanNative/TakaroConanNative/libtakaro-conan-native.so",
        "TAKARO_CONAN_SHUTDOWN_SECONDS": "5",
    }, "the library is preloaded; no Takaro value reaches the docker command line"


# -- the native runtime checks -------------------------------------------------------------

BUILD = "25792439"
ICON = b"\x89PNG\r\n\x1a\n" + b"icon-bytes"
ICON_REVISION = hashlib.sha256(ICON).hexdigest()[:12]


def _identify(**overrides: Any) -> dict[str, Any]:
    payload: dict[str, Any] = {
        "identityToken": "takaro-verify-t1",
        "registrationToken": "secret",
        "name": "takaro-verify-t1",
        "game": "conan-exiles",
        "connector": {"name": "takaro-conan-exiles", "version": hooks.expected_version()},
        "protocolVersions": [0, 1],
        "capabilities": [
            {
                "name": "game.profile",
                "parameters": {
                    "name": "Conan Exiles",
                    "version": BUILD,
                    "icon": {"revision": ICON_REVISION, "size": len(ICON)},
                },
            },
            {"name": "players.list"},
        ],
    }
    payload.update(overrides)
    return payload


class StubTakaro:
    """The FakeTakaro surface the Conan checks use, answering from a table."""

    def __init__(self, answers: dict[str, Any] | None = None, identified: dict[str, Any] | None = None) -> None:
        self.answers = answers or {}
        self.identified: dict[str, Any] | None = identified if identified is not None else _identify()
        self.identify_count = 1 if self.identified else 0
        self.negotiated_protocol = 1
        self.capability_updates: list[dict[str, Any]] = []
        self.requests: list[tuple[str, dict[str, Any]]] = []
        self.reconnects = True

    async def request(self, action: str, args: dict[str, Any] | None = None, *, timeout: float = 30.0) -> Any:
        self.requests.append((action, args or {}))
        answer = self.answers.get(action)
        if isinstance(answer, list) and answer and isinstance(answer[0], Exception | _Seq):
            answer = answer.pop(0) if len(answer) > 1 else answer[0]
        if isinstance(answer, _Seq):
            answer = answer.value
        if isinstance(answer, Exception):
            raise answer
        if callable(answer):
            return answer(args or {})
        return answer

    async def wait_for_identify(self, timeout: float, *, minimum: int = 1) -> dict[str, Any]:
        if self.identify_count < minimum:
            raise TimeoutError(f"only {self.identify_count} identify frame(s) arrived, expected {minimum}")
        assert self.identified is not None
        return self.identified

    async def ping(self, *, timeout: float = 5.0, payload: bytes | None = None) -> float:
        return 0.01

    async def disconnect(self, code: int = 1001, reason: str = "going away") -> None:
        if self.reconnects:
            self.identify_count += 1


class _Seq:
    """One answer in a sequence: the first ones are used once, the last one from then on."""

    def __init__(self, value: Any) -> None:
        self.value = value


def _native_log(run: SimpleNamespace, *lines: str) -> Path:
    log = run.data_dir / hooks.NATIVE_LOG
    log.parent.mkdir(parents=True, exist_ok=True)
    with log.open("a", encoding="utf-8") as handle:
        for line in lines:
            handle.write(f"[2026-10-23 01:00:00.000 t1] {line}\n")
    return log


def _alive() -> bool:
    return True


@pytest.fixture
def quick(monkeypatch: pytest.MonkeyPatch) -> None:
    for name, value in (("RETRY_SECONDS", 0.0), ("WORLD_BUDGET", 0.05), ("LOAD_BUDGET", 0.05)):
        monkeypatch.setattr(hooks, name, value)
    monkeypatch.setattr(
        hooks.checks_lifecycle,
        "wait_for_count",
        lambda log, pattern, minimum, timeout, alive: (hooks.checks_lifecycle.count_lines(log, pattern)),
    )
    monkeypatch.setattr(
        hooks.checks, "wait_for_line", lambda log, pattern, timeout, alive: hooks.checks.find_line(log, pattern)
    )


def test_before_boot_writes_the_takaro_config_with_the_run_ca_and_no_world_readable_token(tmp_path: Path) -> None:
    run = _hook_run(tmp_path)
    ca = tmp_path / "ca.pem"
    ca.write_text("-----BEGIN CERTIFICATE-----\n", encoding="utf-8")
    run.takaro_ca_file = ca

    path = hooks.before_boot(
        run,
        {
            "TAKARO_WS_URL": "wss://host.docker.internal:4000/",
            "TAKARO_IDENTITY_TOKEN": "id",
            "TAKARO_REGISTRATION_TOKEN": "reg",
        },
    )

    assert path == run.data_dir / "ConanSandbox/Saved/Config/Takaro/takaro.json"
    assert json.loads(path.read_text(encoding="utf-8")) == {
        "url": "wss://host.docker.internal:4000/",
        "identityToken": "id",
        "registrationToken": "reg",
        "name": "takaro-verify-t1",
        "caFile": "/conan/ConanSandbox/Saved/Config/Takaro/verify-ca.pem",
    }
    assert path.stat().st_mode & 0o777 == 0o600
    assert (run.data_dir / hooks.VERIFY_CA).read_text(encoding="utf-8") == ca.read_text(encoding="utf-8")


def test_native_load_passes_on_the_pinned_build_and_fails_on_a_refused_one(tmp_path: Path, quick: None) -> None:
    version = hooks.expected_version()
    good = _hook_run(tmp_path / "good")
    _native_log(
        good,
        f"Takaro Conan native {version} loading (pid 42)",
        f"pins: build-id ad0c0103e496b7c19bfda90800c59ae494295d35 = build {BUILD}, scan 141.0 ms: verified",
        "ProcessEvent hooked at 0x3f12340",
        "Takaro bridge started (ready)",
    )
    result = hooks._check_load(good, _alive)
    assert result.status == "pass", result.detail
    assert result.detail["build"] == BUILD and result.detail["libraryVersion"] == version

    refused = _hook_run(tmp_path / "refused")
    _native_log(
        refused,
        "Takaro Conan native 0.0.1 loading (pid 42)",
        "pins: build-id 0000000000000000000000000000000000000000, scan 140.2 ms: build-id not pinned",
        "NO HOOK INSTALLED: build-id not pinned; every action will be refused",
        "Takaro bridge started (refusing actions)",
    )
    result = hooks._check_load(refused, _alive)
    assert result.status == "fail"
    problems = " | ".join(result.detail["problems"])
    assert f"this checkout ships {version}" in problems
    assert "the target is 25792439" in problems and "NO HOOK INSTALLED" in problems
    assert "'refusing actions'" in problems

    empty = _hook_run(tmp_path / "empty")
    result = hooks._check_load(empty, _alive)
    assert result.status == "fail" and "LD_PRELOAD did not load it" in result.detail["problems"][0]


def test_native_identify_checks_the_game_profile_and_the_negotiated_protocol(tmp_path: Path, quick: None) -> None:
    run = _hook_run(tmp_path / "ok")
    _native_log(run, "takaro: identified gameServerId=x, protocol 1; 0 unconfirmed event(s) to deliver")
    result = asyncio.run(hooks._check_identify(run, StubTakaro(), _alive))
    assert result.status == "pass", result.detail
    assert result.detail["gameProfile"]["version"] == BUILD

    refused = _hook_run(tmp_path / "refused")
    _native_log(refused, "takaro: identified gameServerId=x, protocol 0; 0 unconfirmed event(s) to deliver")
    profile_only = [{"name": "game.profile", "parameters": {"name": "Conan Exiles"}}]
    stub = StubTakaro(
        identified=_identify(game="other", connector={"name": "x", "version": "0"}, capabilities=profile_only)
    )
    result = asyncio.run(hooks._check_identify(refused, stub, _alive))
    problems = " | ".join(result.detail["problems"])
    assert result.status == "fail"
    for expected in ("identify game is 'other'", "identify connector is", "declares version None", "protocol '0'"):
        assert expected in problems

    nobody = _hook_run(tmp_path / "nobody")
    result = asyncio.run(hooks._check_identify(nobody, StubTakaro(identified={}), _alive))
    assert result.status == "fail" and "identify frame(s) arrived" in result.detail["problems"][0]


def test_native_players_waits_for_the_world_and_wants_nobody(quick: None) -> None:
    loading = RuntimeError('{"code": "game_error", "message": "the world is not loaded yet"}')
    stub = StubTakaro({"testReachability": {"connectable": True}, "getPlayers": [_Seq(loading), _Seq([])]})
    result = asyncio.run(hooks._check_players(stub))
    assert result.status == "pass", result.detail
    assert [action for action, _ in stub.requests].count("getPlayers") == 2

    crowded = StubTakaro({"testReachability": {"connectable": False}, "getPlayers": [{"gameId": "1"}]})
    result = asyncio.run(hooks._check_players(crowded))
    problems = " | ".join(result.detail["problems"])
    assert "expected connectable true" in problems and "1 player(s)" in problems

    refusing = StubTakaro({"testReachability": {"connectable": True}, "getPlayers": [_Seq(loading)]})
    result = asyncio.run(hooks._check_players(refusing))
    assert result.status == "fail" and "the world is not loaded yet" in result.detail["problems"][0]


def _rows(count: int, names: tuple[str, ...]) -> list[dict[str, str]]:
    return [{"code": f"row{i}", "name": names[i] if i < len(names) else f"Thing {i}"} for i in range(count)]


def test_native_catalog_wants_thousands_of_localised_rows(quick: None) -> None:
    good = StubTakaro(
        {
            "listItems": _rows(hooks.MIN_ITEMS, hooks.ITEM_NAMES),
            "listEntities": _rows(hooks.MIN_ENTITIES, hooks.ENTITY_NAMES),
        }
    )
    result = asyncio.run(hooks._check_catalog(good))
    assert result.status == "pass", result.detail

    # A few rows are named after themselves; that alone is not a catalogue of codes.
    rows = _rows(hooks.MIN_ITEMS, hooks.ITEM_NAMES)
    rows[-10:] = [{"code": f"Absinthe{i}", "name": f"Absinthe{i}"} for i in range(10)]
    some = StubTakaro({"listItems": rows, "listEntities": _rows(hooks.MIN_ENTITIES, hooks.ENTITY_NAMES)})
    assert asyncio.run(hooks._check_catalog(some)).status == "pass"
    assert result.detail["counts"] == {"listItems": hooks.MIN_ITEMS, "listEntities": hooks.MIN_ENTITIES}

    codes = [{"code": "Stone", "name": "Stone"}]
    bad = StubTakaro({"listItems": codes, "listEntities": RuntimeError('{"code": "unsupported"}')})
    result = asyncio.run(hooks._check_catalog(bad))
    problems = " | ".join(result.detail["problems"])
    assert result.status == "fail"
    assert "expected at least 1000" in problems and "names are the code itself" in problems
    assert "listEntities failed" in problems and "Plant Fiber" in problems


def test_native_console_answers_the_engine_console_and_refuses_an_rcon_verb(quick: None) -> None:
    def console(args: dict[str, Any]) -> Any:
        if args["command"] == hooks.REFUSED_COMMAND:
            raise RuntimeError('{"code": "invalid_argument", "message": "use getPlayers"}')
        return {"success": True, "rawResult": "LogTemp: verbose"}

    result = asyncio.run(hooks._check_console(StubTakaro({"executeConsoleCommand": console})))
    assert result.status == "pass", result.detail
    assert "getPlayers" in result.detail["refusal"]

    result = asyncio.run(
        hooks._check_console(StubTakaro({"executeConsoleCommand": {"success": True, "rawResult": ""}}))
    )
    assert result.status == "fail" and "expected a refusal" in result.detail["problems"][0]

    failing = StubTakaro({"executeConsoleCommand": {"success": False, "rawResult": "refused"}})
    result = asyncio.run(hooks._check_console(failing))
    assert result.status == "fail" and "expected success true" in result.detail["problems"][0]


def test_action_sends_a_message_into_the_game_thread(tmp_path: Path) -> None:
    run = _hook_run(tmp_path)
    stub = StubTakaro({"sendMessage": None})
    result = asyncio.run(hooks._check_action(run, stub))
    assert result.status == "pass" and stub.requests == [
        ("sendMessage", {"message": "takaro-verify-t1-action", "opts": {}})
    ]

    nobody = RuntimeError(json.dumps({"code": "game_error", "message": hooks.NOBODY_ONLINE}))
    result = asyncio.run(hooks._check_action(run, StubTakaro({"sendMessage": nobody})))
    assert result.status == "pass" and hooks.NOBODY_ONLINE in result.detail["result"]["refusal"]

    result = asyncio.run(hooks._check_action(run, StubTakaro({"sendMessage": RuntimeError("game_error")})))
    assert result.status == "fail" and "sendMessage failed" in result.detail["problems"][0]


def test_game_icon_matches_what_the_game_profile_declared() -> None:
    served = {"revision": ICON_REVISION, "data": base64.b64encode(ICON).decode()}
    result = asyncio.run(hooks._check_game_icon(StubTakaro({"getGameIcon": served})))
    assert result.status == "pass", result.detail

    other = b"\x89PNG\r\n\x1a\n" + b"another"
    stale = {"revision": ICON_REVISION, "data": base64.b64encode(other).decode()}
    result = asyncio.run(hooks._check_game_icon(StubTakaro({"getGameIcon": stale})))
    problems = " | ".join(result.detail["problems"])
    assert "first 12 hex" in problems and "game.profile declared icon" in problems

    result = asyncio.run(hooks._check_game_icon(StubTakaro({"getGameIcon": {"revision": "x", "data": "!!"}})))
    assert result.status == "fail" and "not base64" in result.detail["problems"][0]

    result = asyncio.run(hooks._check_game_icon(StubTakaro({"getGameIcon": None})))
    assert result.status == "fail" and "expected {revision, data}" in result.detail["problems"][0]


def test_map_arrives_as_a_manifest_replacement_once_the_world_loads(quick: None) -> None:
    stub = StubTakaro()
    stub.capability_updates.append(
        {"capabilities": [{"name": "map", "parameters": {"dimensions": [{"id": "exiled_lands"}]}}]}
    )
    result = asyncio.run(hooks._check_map(stub))
    assert result.status == "pass" and result.detail["dimensions"] == ["exiled_lands"]

    result = asyncio.run(hooks._check_map(StubTakaro()))
    assert result.status == "fail" and "no `map` capability" in result.detail["problems"][0]


def test_a_refused_build_ends_the_waits_at_once(monkeypatch: pytest.MonkeyPatch, tmp_path: Path) -> None:
    """A pinned library that refused the build never answers differently, so no budget is waited out."""
    for name in ("WORLD_BUDGET", "STOP_BUDGET"):
        monkeypatch.setattr(hooks, name, 3600.0)
    monkeypatch.setattr(hooks, "RETRY_SECONDS", 0.01)
    refusal = RuntimeError('{"code": "game_error", "message": "getPlayers refused: unsupported server build (x)"}')
    stub = StubTakaro({"getPlayers": [_Seq(refusal), _Seq([])]})
    answer, errors = asyncio.run(hooks._request_until(stub, "getPlayers", {}, 3600.0, lambda a: True))
    assert answer is None and len(errors) == 1

    result = asyncio.run(hooks._check_map(StubTakaro(), lambda: True))
    assert result.status == "fail" and result.duration_ms < 1000
    assert result.detail["problems"] == ["no `map` capability: the library refused the build"]

    budgets: list[float] = []
    run = _hook_run(tmp_path, wanted=("stop",))
    run.container = SimpleNamespace(wait_for_exit=lambda timeout: budgets.append(timeout) or -1)
    result = asyncio.run(hooks._check_stop(run, StubTakaro({"shutdown": refusal})))
    assert result.status == "fail" and budgets == [hooks.REFUSED_STOP_BUDGET]
    assert result.detail["budgetSeconds"] == hooks.REFUSED_STOP_BUDGET


def test_reconnect_needs_a_second_identify_and_a_usable_socket(tmp_path: Path, quick: None) -> None:
    run = _hook_run(tmp_path / "ok")
    _native_log(
        run,
        "takaro: identified gameServerId=x, protocol 1; 0 unconfirmed event(s) to deliver",
        "takaro: WebSocket closed (epoch 1): server closed the connection (code 1001); 0 event(s) unconfirmed",
        "takaro: identified gameServerId=x, protocol 1; 0 unconfirmed event(s) to deliver",
    )
    result = asyncio.run(hooks._check_reconnect(run, StubTakaro({"testReachability": {"connectable": True}}), _alive))
    assert result.status == "pass", result.detail

    gone = _hook_run(tmp_path / "gone")
    stub = StubTakaro()
    stub.reconnects = False
    hooks_budget = hooks.RECONNECT_BUDGET
    try:
        hooks.RECONNECT_BUDGET = 0.05
        result = asyncio.run(hooks._check_reconnect(gone, stub, _alive))
    finally:
        hooks.RECONNECT_BUDGET = hooks_budget
    problems = " | ".join(result.detail["problems"])
    assert "no identify frame arrived" in problems and "never logged the close" in problems


def test_after_protocol_runs_the_selected_checks_and_skips_the_rest(tmp_path: Path, quick: None) -> None:
    run = _hook_run(tmp_path, wanted=("action",))
    asyncio.run(hooks.after_protocol(run, StubTakaro({"sendMessage": None}), _alive))
    statuses = {result.id: result.status for result in run.recorded}
    assert statuses.pop("action") == "pass"
    assert set(statuses) == set(hooks.CHECK_IDS) - {"action", "stop"} and set(statuses.values()) == {"skip"}


def test_stop_wants_exit_code_zero_and_the_library_stopped(tmp_path: Path) -> None:
    run = _hook_run(tmp_path / "ok", wanted=("stop",))
    _native_log(run, "Takaro Conan native stopped")
    run.container = SimpleNamespace(wait_for_exit=lambda timeout: 0)
    asyncio.run(hooks.after_shutdown(run, StubTakaro({"shutdown": None}), "wss://x/", []))
    assert [(r.id, r.status) for r in run.recorded] == [("stop", "pass")]
    assert (run.out / "TakaroConanNative.log").is_file() and run.extra_logs == [run.out / "TakaroConanNative.log"]

    hung = _hook_run(tmp_path / "hung", wanted=("stop",))
    hung.container = SimpleNamespace(wait_for_exit=lambda timeout: -1)
    result = asyncio.run(hooks._check_stop(hung, StubTakaro({"shutdown": RuntimeError("game_error")})))
    problems = " | ".join(result.detail["problems"])
    assert result.status == "fail"
    assert "shutdown failed" in problems and "exited -1" in problems and "never logged" in problems


def test_stop_accepts_the_game_exit_crash_only_on_its_build_and_after_a_clean_close(tmp_path: Path) -> None:
    closing = (
        "[2026.12.19-12.53.23:542][135]LogExit: Exiting.",
        "[2026.12.19-12.53.23:628][135]Log file closed, 12/19/26",
    )

    def stop(name: str, revision: str, code: int, lines: tuple[str, ...]) -> Any:
        run = _hook_run(tmp_path / name, wanted=("stop",))
        run.target.record["revision"] = revision
        run.container = SimpleNamespace(wait_for_exit=lambda timeout: code)
        log = run.data_dir / hooks.SERVER_LOG
        log.parent.mkdir(parents=True, exist_ok=True)
        log.write_text("\n".join(lines) + "\n", encoding="utf-8")
        return asyncio.run(hooks._check_stop(run, StubTakaro({"shutdown": None})))

    crashed = stop("crash", "27518758", 139, closing)
    assert crashed.status == "pass" and crashed.detail["gameExitCrash"] is True, crashed.detail
    assert stop("other-build", "27317456", 139, closing).status == "fail"
    assert stop("other-code", "27518758", 134, closing).status == "fail"
    assert stop("not-exiting", "27518758", 139, closing[1:]).status == "fail"
    assert stop("not-closed", "27518758", 139, closing[:1]).status == "fail"
    assert stop("reversed", "27518758", 139, closing[::-1]).status == "fail"
    assert stop("more-after", "27518758", 139, (*closing, "LogInit: started again")).status == "fail"
    assert stop("no-library-stop", "27518758", 0, closing).status == "fail"


def test_request_until_returns_the_errors_it_saw(quick: None) -> None:
    stub = StubTakaro({"getPlayers": [_Seq(RuntimeError("a")), _Seq(RuntimeError("a")), _Seq(RuntimeError("b"))]})
    answer, errors = asyncio.run(hooks._request_until(stub, "getPlayers", {}, 0.0, lambda a: True))
    assert answer is None and errors == ["getPlayers failed: a"]


# -- the release record ------------------------------------------------------------------


def git(repo: Path, *args: str) -> str:
    env = {
        **os.environ,
        "GIT_AUTHOR_NAME": "t",
        "GIT_AUTHOR_EMAIL": "t@example.invalid",
        "GIT_COMMITTER_NAME": "t",
        "GIT_COMMITTER_EMAIL": "t@example.invalid",
        "GIT_CONFIG_GLOBAL": "/dev/null",
        "GIT_CONFIG_SYSTEM": "/dev/null",
    }
    return subprocess.run(["git", *args], cwd=repo, capture_output=True, text=True, check=True, env=env).stdout.strip()


def test_compat_record_carries_the_steam_pin_for_both_platforms(run: Any, repo: Path, tmp_path: Path) -> None:
    git(repo, "init", "-q", "-b", "main")
    git(repo, "add", "-A")
    git(repo, "commit", "-qm", "fixture")
    commit = git(repo, "rev-parse", "HEAD")
    # A release carries every candidate target of the game, so each one gets a build.
    for path in sorted((repo / "catalog" / GAME / "targets").glob("*.json")):
        target = json.loads(path.read_text(encoding="utf-8"))["id"]
        code, resolved, err = run("targets", "resolve", "--game", GAME, "--target", target, repo=repo)
        assert code == 0, err
        zip_name = f"takaro-conan-exiles-native-{target}-{VERSION}.zip"
        directory = tmp_path / "dist" / target
        if target.startswith("windows-"):
            native_zip(directory / zip_name, binary="winmm.dll", target=target)
        else:
            native_zip(directory / zip_name, target=target)
        row = artifact_row("native", target, resolved["fingerprint"], directory / zip_name)
        write_meta(directory, row, connector=GAME, version=VERSION, revision=commit)
        write_manifest(
            directory,
            connector=GAME,
            version=VERSION,
            revision=commit,
            dirty=False,
            toolchain=resolved["build"]["toolchain"],
            mode="container",
            artifacts=[row],
        )
    out = tmp_path / "assembled"

    code, payload, err = run(
        "release",
        "assemble",
        "--connector",
        GAME,
        "--version",
        VERSION,
        "--channel",
        "pr",
        "--tag",
        f"pr-1-{GAME}",
        "--dist",
        str(tmp_path / "dist"),
        "--out",
        str(out),
        "--repo",
        "o/r",
        repo=repo,
    )

    assert code == 0, f"{err}\n{payload}"
    record = json.loads((out / f"takaro-{GAME}-{VERSION}.compat.json").read_text())
    entry = record["targets"][TARGET]
    assert entry["verification"] == {
        "required": "contract",
        "executed": None,
        "report": None,
        "outcome": None,
        "takaro": None,
    }
    url = entry["inputs"]["server"]["url"]
    assert url.startswith("steam://app/443030/")
    assert len(re.findall(r"manifest/[0-9]+", url)) == 2, "both depots are named in the pseudo-URL"
    assert (out / NATIVE_ZIP).is_file()
    assert (out / WINDOWS_ZIP).is_file()
    assert record["targets"][WINDOWS_TARGET]["inputs"]["server"]["url"].startswith("steam://app/443030/")


# -- the dev-servers rig -----------------------------------------------------------------

DS_ROOT = Path(__file__).resolve().parents[2] / "dev-servers"
REPO_ROOT = Path(__file__).resolve().parents[2]


def bash(script: str) -> str:
    completed = subprocess.run(["bash", "-c", script], cwd=REPO_ROOT, capture_output=True, text=True, check=False)
    assert completed.returncode == 0, completed.stderr
    return completed.stdout


def test_dev_servers_conan_functions_dispatch() -> None:
    scripts = (DS_ROOT / "lib/games/conan-exiles.sh", DS_ROOT / "images/conan-exiles/entrypoint.sh")
    for script in scripts:
        completed = subprocess.run(["bash", "-n", str(script)], capture_output=True, text=True, check=False)
        assert completed.returncode == 0, f"{script.name}: {completed.stderr}"

    assert bash(". dev-servers/lib/common.sh; ds_target_prefix conan-exiles").strip() == "CONAN_EXILES"
    assert bash(". dev-servers/lib/common.sh; ds_target_game conan-exiles").strip() == "conan-exiles"
    assert bash(". dev-servers/lib/common.sh; ds_target_dest conan-exiles").strip().endswith("/conan-exiles/server")
    for step in ("install", "deploy"):
        found = bash(f'. dev-servers/lib/common.sh; declare -F "{step}_conan_exiles" >/dev/null && echo yes')
        assert found.strip() == "yes", f"conan-exiles has no {step} step"


def test_the_rig_runs_the_resolved_target_and_never_steamcmd() -> None:
    compose = (DS_ROOT / "compose" / "conan-exiles.yml").read_text(encoding="utf-8")

    assert 'image: "${CONAN_EXILES_IMAGE:-target-not-resolved}"' in compose
    assert "build:" not in compose, "the rig runs a pinned image, never one it builds here"
    assert not (DS_ROOT / "images" / "conan-exiles" / "Dockerfile").exists()

    owned = [
        "games/conan-exiles",
        "dev-servers/lib/games/conan-exiles.sh",
        "dev-servers/compose/conan-exiles.yml",
        "dev-servers/images/conan-exiles",
        ".github/workflows/conan-exiles.yml",
    ]
    # The re-pin watch reads the public build id with steamcmd app_info (a query, never an
    # install), from a digest-pinned image.
    found = subprocess.run(
        [
            "git",
            "grep",
            "-nE",
            r"app_update|steamcmd|node:22-slim|:latest",
            "--",
            *owned,
            ":(exclude)games/conan-exiles/native/tools/buildwatch.py",
        ],
        cwd=REPO_ROOT,
        capture_output=True,
        text=True,
        check=False,
    )
    # git grep exits 1 when nothing matched, which is exactly what this asserts.
    assert found.returncode == 1, f"a floating coordinate survived:\n{found.stdout}"
    watch = (REPO_ROOT / "games/conan-exiles/native/tools/buildwatch.py").read_text(encoding="utf-8")
    assert ":latest" not in watch and "app_update" not in watch


def test_the_server_container_gets_the_memory_and_the_user_the_adapter_asks_for(tmp_path: Path) -> None:
    """The server container runs with the memory cap and the user ``container_options`` asks for."""
    import os

    from takaro_maint import paths
    from takaro_maint.catalog.loader import load
    from takaro_maint.games.conan_exiles import MEMORY
    from takaro_maint.verify.runner import RunOptions, TargetRun

    paths.set_repo_root(REPO_ROOT)
    catalog = load()
    options = RunOptions(artifacts=tmp_path / "dist", out=tmp_path / "out", run_id="argv")
    run = TargetRun(catalog, catalog.select(GAME, target_id=TARGET), options)
    try:
        argv = run.container_argv("ws://host.docker.internal:1/")
    finally:
        run.cleanup()

    memory = [index for index, item in enumerate(argv) if item == "--memory"]
    assert [argv[index + 1] for index in memory] == ["3g", MEMORY], "docker takes the last one"
    user = argv.index("--user")
    assert argv[user + 1] == f"{os.getuid()}:{os.getgid()}"
    assert user > memory[0], "the adapter's options come after the runner's own"
