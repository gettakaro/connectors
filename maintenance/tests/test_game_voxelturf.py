"""The Voxel Turf target: catalog, resolution, artifact naming, deploy.

The server is a Windows Steam depot install that needs an account owning the game; the connector is one
zip with the Lua mod (``mods/takaro``) and the relay (``takaro-relay``). The target claims ``contract``.
"""

from __future__ import annotations

import io
import json
import tomllib
import zipfile
from pathlib import Path
from typing import Any

import pytest

from takaro_maint.exit_codes import ConflictError
from takaro_maint.games import adapter_for

GAME = "voxelturf"
TARGET = "windows-27030080"
VERSION = "0.1.0-dev.abc1234"
ARTIFACT = f"takaro-voxelturf-27030080-{VERSION}.zip"
COMPONENT = {"role": "mod", "artifact": ARTIFACT, "installDir": "TakaroVoxelTurf"}
REPO_ROOT = Path(__file__).resolve().parents[2]


def record() -> dict[str, Any]:
    path = REPO_ROOT / "catalog" / GAME / "targets" / f"{TARGET}.json"
    return json.loads(path.read_text(encoding="utf-8"))  # type: ignore[no-any-return]


def test_the_catalog_accepts_the_target(run: Any) -> None:
    code, payload, _ = run("catalog", "validate")

    assert code == 0, payload
    rows = [check for check in payload["checks"] if check["file"].endswith(f"{GAME}/targets/{TARGET}.json")]
    assert rows
    assert all(check["status"] == "pass" for check in rows), rows


def test_the_steam_pin_is_exact_and_needs_an_owning_account() -> None:
    server = record()["inputs"]["server"]

    assert (server["app"], server["branch"], server["buildid"]) == (526340, "public", 27030080)
    assert server["depots"]["526342"]["manifest"] == "906097086686347295"
    assert server["credentials"] == {"accountEnv": "STEAM_USER"}


def test_the_builder_image_starts_from_the_pinned_toolchain() -> None:
    image = record()["build"]["toolchain"]
    dockerfile = (REPO_ROOT / "games" / GAME / "Dockerfile.builder").read_text(encoding="utf-8")

    assert f"FROM {image['image']}:{image['tag']}@{image['digest']}\n" in dockerfile


def test_the_recorded_crates_are_the_locked_ones() -> None:
    lock = tomllib.loads((REPO_ROOT / "games" / GAME / "relay" / "Cargo.lock").read_text(encoding="utf-8"))
    locked = {f"crates.io:{p['name']}:{p['version']}": p.get("checksum") for p in lock["package"]}

    for dep in record()["build"]["deps"].values():
        assert locked[dep["coordinate"]] == dep["sha256"]


def test_resolve_names_the_artifact(run: Any) -> None:
    code, payload, err = run("targets", "resolve", "--game", GAME, "--target", TARGET, "--prefix", "VOXELTURF")

    assert code == 0, err
    env = adapter_for(GAME).env(payload, "VOXELTURF")
    assert env["VOXELTURF_ARTIFACT_MOD"] == "takaro-voxelturf-27030080-{version}.zip"
    assert env["VOXELTURF_STEAM_BUILDID"] == "27030080"


def test_the_server_banner_is_the_runtime_identity() -> None:
    adapter = adapter_for(GAME)

    parsed = adapter.parse_runtime_identity("Turf-1.9.10 [7qi7]")
    assert parsed == {"gameVersion": "1.9.10", "loader": "voxelturf", "loaderVersion": None}
    assert adapter.parse_runtime_identity("Host identity created.") is None


def _entries() -> dict[str, bytes]:
    lua = "mods/takaro/scripts/"
    return {
        "takaro-relay/takaro-voxelturf.exe": b"exe",
        "takaro-relay/takaro-voxelturf": b"elf",
        "takaro-relay/TakaroConfig.txt.example": b"REGISTRATION_TOKEN=\n",
        "takaro-relay/takaro-target.json": json.dumps({"connectorVersion": VERSION}).encode(),
        lua + "server_scripts.txt": b"scripts/takaro/main.lua\n",
        lua + "takaro_settings.lua": b"TAKARO_SECRET = 0\n",
        lua + "takaro/game.lua": b"game",
        lua + "takaro/json.lua": b"json",
        lua + "takaro/link.lua": b"link",
        lua + "takaro/main.lua": b"main",
    }


def _zip(path: Path, entries: dict[str, bytes]) -> Path:
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w") as archive:
        for name, data in entries.items():
            archive.writestr(name, data)
    path.write_bytes(buffer.getvalue())
    return path


def test_deploy_replaces_the_files_and_keeps_the_settings(tmp_path: Path) -> None:
    dest = tmp_path / "server"
    root = dest / "TakaroVoxelTurf"
    config = root / "takaro-relay" / "TakaroConfig.txt"
    secret = root / "mods" / "takaro" / "scripts" / "takaro_settings.lua"
    for path, text in ((config, "REGISTRATION_TOKEN=x\n"), (secret, "TAKARO_SECRET = 42\n")):
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text)
    (root / "takaro-relay" / "takaro-voxelturf.exe").write_bytes(b"old")

    adapter_for(GAME).after_deploy(dest, COMPONENT, _zip(tmp_path / ARTIFACT, _entries()))

    assert (root / "takaro-relay" / "takaro-voxelturf.exe").read_bytes() == b"exe"
    assert (root / "mods" / "takaro" / "scripts" / "takaro" / "main.lua").read_bytes() == b"main"
    assert config.read_text() == "REGISTRATION_TOKEN=x\n"
    assert secret.read_text() == "TAKARO_SECRET = 42\n"


def test_a_first_deploy_writes_the_settings_template(tmp_path: Path) -> None:
    dest = tmp_path / "server"

    adapter_for(GAME).after_deploy(dest, COMPONENT, _zip(tmp_path / ARTIFACT, _entries()))

    assert (dest / "TakaroVoxelTurf/mods/takaro/scripts/takaro_settings.lua").read_bytes() == b"TAKARO_SECRET = 0\n"


@pytest.mark.parametrize(
    ("extra", "missing"),
    [
        ({"../evil.so": b"x"}, None),
        ({"server.cfg": b"x"}, None),
        ({}, "takaro-relay/takaro-voxelturf.exe"),
        ({"takaro-relay/takaro-target.json": b"not json"}, None),
    ],
)
def test_deploy_refuses_a_zip_that_is_not_a_release(
    tmp_path: Path, extra: dict[str, bytes], missing: str | None
) -> None:
    entries = {**_entries(), **extra}
    if missing:
        del entries[missing]
    dest = tmp_path / "server"

    with pytest.raises(ConflictError):
        adapter_for(GAME).after_deploy(dest, COMPONENT, _zip(tmp_path / ARTIFACT, entries))

    assert not dest.exists(), "nothing may be written before the zip is checked"
