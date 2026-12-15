"""The Source games served by the shared SourceMod plugin: Left 4 Dead 2 and Counter-Strike: Source.

Each server is a Steam depot install (Linux or Windows); the connector is the SourceMod plugin
takaro_<game>.smx, built from games/source-sm plus the game's adapter, with the ProjectSky websocket
and json extensions, shipped as one zip per platform that mirrors the server's game folder. No runtime
image runs these servers, so the targets claim ``contract`` and the workflows pass ``runtime: false``.
"""

from __future__ import annotations

import io
import json
import zipfile
from pathlib import Path
from typing import Any

import pytest

from takaro_maint.exit_codes import ConflictError, UsageError
from takaro_maint.games import adapter_for

SM = "addons/sourcemod"
VERSION = "0.1.0-dev.abc1234"
REPO_ROOT = Path(__file__).resolve().parents[2]

#: game id -> (Steam app, build, shared content depot, game folder, version line, game version)
GAMES = {
    "l4d2": (222860, 26770943, "222861", "left4dead2", "Version 2.2.4.3 (left4dead2)", "2.2.4.3"),
    "css": (232330, 25338297, "232330", "cstrike", "Server version:       11003710", "11003710"),
}
TARGETS = [(game, f"{platform}-{spec[1]}") for game, spec in GAMES.items() for platform in ("linux", "windows")]


def record(game: str, target: str) -> dict[str, Any]:
    path = REPO_ROOT / "catalog" / game / "targets" / f"{target}.json"
    return json.loads(path.read_text(encoding="utf-8"))  # type: ignore[no-any-return]


def test_catalog_validate_accepts_every_target(run: Any) -> None:
    code, payload, _ = run("catalog", "validate")

    assert code == 0, payload
    for game, target in TARGETS:
        rows = [check for check in payload["checks"] if check["file"] == f"catalog/{game}/targets/{target}.json"]
        assert {check["id"] for check in rows} >= {"build-script-exists", "no-null-hash"}, (game, target)
        assert all(check["status"] == "pass" for check in rows), rows


@pytest.mark.parametrize(("game", "target"), TARGETS)
def test_the_steam_pin_is_exact_and_anonymous(game: str, target: str) -> None:
    app, build, shared, _folder, _line, _version = GAMES[game]
    platform = target.split("-")[0]
    document = record(game, target)
    server = document["inputs"]["server"]

    assert (server["app"], server["branch"], server["buildid"], server["os"]) == (app, "public", build, platform)
    assert shared in server["depots"] and len(server["depots"]) == 2
    assert all(depot["manifest"] != "0" for depot in server["depots"].values())
    assert server["credentials"] is None
    binary = "srcds_linux" if platform == "linux" else "srcds.exe"
    assert len(server["files"][binary]["sha256"]) == 64
    assert all(set(entry["sha256"]) != {"0"} for entry in server["files"].values())
    assert document["default"] is True


@pytest.mark.parametrize(("game", "target"), TARGETS)
def test_the_build_pins_the_compiler_and_extensions_by_hash(game: str, target: str) -> None:
    deps = record(game, target)["build"]["deps"]

    shared = {"sourcemod", "websocket-license", "json-license", "websocket-linux", "json-linux"}
    expected = shared | ({"websocket-windows", "json-windows"} if target.startswith("windows") else set())
    assert set(deps) == expected
    assert all(len(dep["sha256"]) == 64 for dep in deps.values())
    assert deps["sourcemod"]["coordinate"] == "alliedmodders:sourcemod-linux:1.13.0-git7477"
    assert record(game, target)["build"]["script"] == f"games/{game}/scripts/build-release.sh"


@pytest.mark.parametrize(("game", "target"), TARGETS)
def test_the_targets_claim_contract_and_keep_operator_state(game: str, target: str) -> None:
    folder = GAMES[game][3]
    document = record(game, target)

    assert document["verification"]["required"] == "contract"
    assert document["components"] == [
        {"role": "plugin", "artifact": f"takaro-{game}-{target}-{{version}}.zip", "installDir": folder}
    ]
    assert f"{folder}/cfg/sourcemod/takaro_{game}.cfg" in document["preserve"]
    assert f"{folder}/addons/sourcemod/data/takaro_{game}_bans.txt" in document["preserve"]
    assert f"{folder}/addons/sourcemod/data/takaro_{game}_sessions.txt" in document["preserve"]
    text = (REPO_ROOT / ".github" / "workflows" / f"{game}.yml").read_text(encoding="utf-8")
    assert "runtime: false" in text
    assert f"scripts/release-params.sh {game}" in text
    assert f"node games/source-sm/tests/validate-static.mjs {game}" in text
    assert "'games/source-sm/**'" in text


@pytest.mark.parametrize(("game", "target"), TARGETS)
def test_resolve_names_the_artifact_and_build_inputs(run: Any, game: str, target: str) -> None:
    code, payload, err = run("targets", "resolve", "--game", game, "--target", target, "--prefix", "SRC")
    assert code == 0, err

    env = adapter_for(game).env(payload, "SRC")
    assert env["SRC_STEAM_BUILDID"] == str(GAMES[game][1])
    assert env["SRC_PLATFORM"] == target.split("-")[0]
    assert env["SRC_ARTIFACT_PLUGIN"] == f"takaro-{game}-{target}-{{version}}.zip"
    assert env["SRC_DEP_SOURCEMOD_URL"].endswith("/sourcemod-1.13.0-git7477-linux.tar.gz")


@pytest.mark.parametrize("game", GAMES)
def test_the_version_command_output_is_the_runtime_identity(game: str) -> None:
    line, version = GAMES[game][4], GAMES[game][5]

    assert adapter_for(game).parse_runtime_identity(line) == {
        "gameVersion": version,
        "loader": "sourcemod",
        "loaderVersion": None,
    }
    assert adapter_for(game).parse_runtime_identity("Exe version 11191711 (tf)") is None


# -- deploy ---------------------------------------------------------------------------------


def _zip(path: Path, entries: dict[str, bytes]) -> Path:
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w") as archive:
        for name, data in entries.items():
            archive.writestr(name, data)
    path.write_bytes(buffer.getvalue())
    return path


def _release_entries(game: str) -> dict[str, bytes]:
    return {
        f"{SM}/plugins/takaro_{game}.smx": b"new",
        f"{SM}/extensions/websocket.ext.so": b"ws",
        f"{SM}/extensions/json.ext.so": b"json",
        f"{SM}/scripting/takaro_{game}.sp": b"src",
        f"{SM}/scripting/takaro_source_core.inc": b"core",
        f"{SM}/takaro-target.json": json.dumps({"connectorVersion": VERSION}).encode(),
        f"{SM}/data/takaro_{game}_icon.png": b"png",
        f"cfg/sourcemod/takaro_{game}.cfg": f'takaro_{game}_registration_token ""\n'.encode(),
    }


def _component(game: str) -> dict[str, str]:
    target = f"linux-{GAMES[game][1]}"
    return {"role": "plugin", "artifact": f"takaro-{game}-{target}-{VERSION}.zip", "installDir": GAMES[game][3]}


@pytest.mark.parametrize("game", GAMES)
def test_deploy_unpacks_over_the_game_folder_and_keeps_the_operator_config(tmp_path: Path, game: str) -> None:
    dest = tmp_path / "server"
    root = dest / GAMES[game][3]
    config = root / f"cfg/sourcemod/takaro_{game}.cfg"
    config.parent.mkdir(parents=True)
    config.write_text(f'takaro_{game}_registration_token "x"\n')
    (root / f"{SM}/plugins").mkdir(parents=True)
    (root / f"{SM}/plugins/takaro_{game}.smx").write_bytes(b"old")
    component = _component(game)

    adapter_for(game).after_deploy(dest, component, _zip(tmp_path / component["artifact"], _release_entries(game)))

    assert (root / f"{SM}/plugins/takaro_{game}.smx").read_bytes() == b"new"
    assert (root / f"{SM}/scripting/takaro_source_core.inc").read_bytes() == b"core"
    assert config.read_text() == f'takaro_{game}_registration_token "x"\n'


@pytest.mark.parametrize("game", GAMES)
def test_a_first_deploy_writes_the_config_template(tmp_path: Path, game: str) -> None:
    dest = tmp_path / "server"
    component = _component(game)

    adapter_for(game).after_deploy(dest, component, _zip(tmp_path / component["artifact"], _release_entries(game)))

    config = dest / GAMES[game][3] / f"cfg/sourcemod/takaro_{game}.cfg"
    assert config.read_text() == f'takaro_{game}_registration_token ""\n'


@pytest.mark.parametrize("game", GAMES)
@pytest.mark.parametrize(
    ("extra", "missing"),
    [
        ({"../evil.so": b"x"}, None),
        ({"maps/evil.bsp": b"x"}, None),
        ({"cfg/server.cfg": b"rcon_password x"}, None),
        ({"addons/sourcemod/configs/admins_simple.ini": b'"STEAM_0:1:1" "99:z"'}, None),
        ({f"{SM}/plugins/other.smx": b"x"}, None),
        ({"BANS": b"76561198000000000"}, None),
        ({"SESSIONS": b"76561198000000000\tname"}, None),
        ({}, "PLUGIN"),
    ],
)
def test_deploy_refuses_a_zip_that_escapes_carries_state_or_is_incomplete(
    tmp_path: Path, game: str, extra: dict[str, bytes], missing: str | None
) -> None:
    entries = _release_entries(game)
    for name, data in extra.items():
        state = {"BANS": f"{SM}/data/takaro_{game}_bans.txt", "SESSIONS": f"{SM}/data/takaro_{game}_sessions.txt"}
        entries[state.get(name, name)] = data
    if missing:
        del entries[f"{SM}/plugins/takaro_{game}.smx"]
    component = _component(game)

    with pytest.raises((ConflictError, UsageError)):
        adapter_for(game).after_deploy(tmp_path / "server", component, _zip(tmp_path / component["artifact"], entries))
