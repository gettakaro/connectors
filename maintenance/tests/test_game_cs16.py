"""The Counter-Strike 1.6 target: catalog, resolution, artifact naming, deploy.

The server is an anonymous Steam depot install; the connector is one Metamod plugin folder,
``addons/takaro``, for Linux and Windows. The target claims ``contract``.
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
from takaro_maint.providers.steam import BRANCH_RE

GAME = "cs16"
TARGET = "linux-5433925"
VERSION = "0.1.0-dev.abc1234"
ARTIFACT = f"takaro-cs16-5433925-{VERSION}.zip"
COMPONENT = {"role": "mod", "artifact": ARTIFACT, "installDir": "cstrike"}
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


def test_the_steam_pin_is_exact_and_anonymous() -> None:
    server = record()["inputs"]["server"]

    assert (server["app"], server["branch"], server["buildid"]) == (90, "steam_legacy", 5433925)
    assert server["depots"]["1006"]["manifest"] == "4559160656493359681"
    assert server["credentials"] is None


def test_the_builder_image_starts_from_the_pinned_toolchain() -> None:
    image = record()["build"]["toolchain"]
    dockerfile = (REPO_ROOT / "games" / GAME / "Dockerfile.builder").read_text(encoding="utf-8")

    assert f"FROM {image['image']}:{image['tag']}@{image['digest']}\n" in dockerfile


def test_the_recorded_crates_are_the_locked_ones() -> None:
    lock = tomllib.loads((REPO_ROOT / "games" / GAME / "core" / "Cargo.lock").read_text(encoding="utf-8"))
    locked = {f"crates.io:{p['name']}:{p['version']}": p.get("checksum") for p in lock["package"]}

    for dep in record()["build"]["deps"].values():
        assert locked[dep["coordinate"]] == dep["sha256"]


def test_resolve_names_the_artifact(run: Any) -> None:
    code, payload, err = run("targets", "resolve", "--game", GAME, "--target", TARGET, "--prefix", "CS16")

    assert code == 0, err
    env = adapter_for(GAME).env(payload, "CS16")
    assert env["CS16_ARTIFACT_MOD"] == "takaro-cs16-5433925-{version}.zip"
    assert env["CS16_STEAM_BUILDID"] == "5433925"


def test_the_server_banner_is_the_runtime_identity() -> None:
    adapter = adapter_for(GAME)

    parsed = adapter.parse_runtime_identity("Exe version 1.1.2.7/Stdio (cstrike)")
    assert parsed == {"gameVersion": "1.1.2.7", "loader": "metamod", "loaderVersion": None}
    assert adapter.parse_runtime_identity("Host identity created.") is None


def _entries() -> dict[str, bytes]:
    return {
        "addons/takaro/takaro_mm_i386.so": b"so",
        "addons/takaro/takaro_mm.dll": b"dll",
        "addons/takaro/TakaroConfig.txt.example": b"REGISTRATION_TOKEN=\n",
        "addons/takaro/takaro-target.json": json.dumps({"connectorVersion": VERSION}).encode(),
    }


def _zip(path: Path, entries: dict[str, bytes]) -> Path:
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w") as archive:
        for name, data in entries.items():
            archive.writestr(name, data)
    path.write_bytes(buffer.getvalue())
    return path


def test_deploy_replaces_the_plugin_and_keeps_the_settings(tmp_path: Path) -> None:
    dest = tmp_path / "server"
    folder = dest / "cstrike" / "addons" / "takaro"
    folder.mkdir(parents=True)
    (folder / "TakaroConfig.txt").write_text("REGISTRATION_TOKEN=x\n")
    (folder / "takaro_mm_i386.so").write_bytes(b"old")

    adapter_for(GAME).after_deploy(dest, COMPONENT, _zip(tmp_path / ARTIFACT, _entries()))

    assert (folder / "takaro_mm_i386.so").read_bytes() == b"so"
    assert (folder / "takaro_mm.dll").read_bytes() == b"dll"
    assert (folder / "TakaroConfig.txt").read_text() == "REGISTRATION_TOKEN=x\n"


@pytest.mark.parametrize(
    ("extra", "missing"),
    [
        ({"../evil.so": b"x"}, None),
        ({"server.cfg": b"x"}, None),
        ({}, "addons/takaro/takaro_mm.dll"),
        ({"addons/takaro/takaro-target.json": b"not json"}, None),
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


def test_the_steam_watch_can_be_scanned() -> None:
    """A bad watch block fails the whole maintenance run, not just this game's scan."""
    game = json.loads((REPO_ROOT / "catalog" / GAME / "game.json").read_text(encoding="utf-8"))
    watch = game["sources"]["steam"]["watch"]

    assert all(BRANCH_RE.match(channel["branch"]) for channel in watch["channels"].values())
    # 1006 is the shared Steamworks redistributable: app 90 lists no manifest for it on steam_legacy.
    assert watch["depots"] == ["4"]
