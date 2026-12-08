"""The Arma 3 target: catalog, resolution, artifact naming, deploy.

The server is a Linux Steam depot install that needs an account owning the game; the connector is one
server mod, ``@takaro``, for Linux and Windows. The target claims ``contract``.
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

GAME = "arma3"
TARGET = "linux-25600558"
VERSION = "0.1.0-dev.abc1234"
ARTIFACT = f"takaro-arma3-25600558-{VERSION}.zip"
COMPONENT = {"role": "mod", "artifact": ARTIFACT, "installDir": "TakaroArma3Mod"}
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

    assert (server["app"], server["branch"], server["buildid"]) == (233780, "public", 25600558)
    assert server["depots"]["233781"]["manifest"] == "7537897226759777739"
    assert server["depots"]["233783"]["manifest"] == "1031210325972237925"
    assert server["credentials"] == {"accountEnv": "STEAM_USER"}


def test_the_builder_image_starts_from_the_pinned_toolchain() -> None:
    image = record()["build"]["toolchain"]
    dockerfile = (REPO_ROOT / "games" / GAME / "Dockerfile.builder").read_text(encoding="utf-8")

    assert f"FROM {image['image']}:{image['tag']}@{image['digest']}\n" in dockerfile


def test_the_recorded_crates_are_the_locked_ones() -> None:
    lock = tomllib.loads((REPO_ROOT / "games" / GAME / "extension" / "Cargo.lock").read_text(encoding="utf-8"))
    locked = {f"crates.io:{p['name']}:{p['version']}": p.get("checksum") for p in lock["package"]}

    for dep in record()["build"]["deps"].values():
        assert locked[dep["coordinate"]] == dep["sha256"]


def test_resolve_names_the_artifact(run: Any) -> None:
    code, payload, err = run("targets", "resolve", "--game", GAME, "--target", TARGET, "--prefix", "ARMA3")

    assert code == 0, err
    env = adapter_for(GAME).env(payload, "ARMA3")
    assert env["ARMA3_ARTIFACT_MOD"] == "takaro-arma3-25600558-{version}.zip"
    assert env["ARMA3_STEAM_BUILDID"] == "25600558"


def test_the_server_banner_is_the_runtime_identity() -> None:
    adapter = adapter_for(GAME)

    parsed = adapter.parse_runtime_identity("Arma 3 Console version 2.22.154089 x64 : port 2302")
    assert parsed == {"gameVersion": "2.22.154089", "loader": "arma3", "loaderVersion": None}
    assert adapter.parse_runtime_identity("Host identity created.") is None


def _entries() -> dict[str, bytes]:
    return {
        "@takaro/addons/takaro_server.pbo": b"pbo",
        "@takaro/takaro_x64.so": b"so",
        "@takaro/takaro_x64.dll": b"dll",
        "@takaro/mod.cpp": b"name",
        "@takaro/TakaroConfig.txt.example": b"REGISTRATION_TOKEN=\n",
        "@takaro/takaro-target.json": json.dumps({"connectorVersion": VERSION}).encode(),
    }


def _zip(path: Path, entries: dict[str, bytes]) -> Path:
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w") as archive:
        for name, data in entries.items():
            archive.writestr(name, data)
    path.write_bytes(buffer.getvalue())
    return path


def test_deploy_replaces_the_mod_and_keeps_the_settings(tmp_path: Path) -> None:
    dest = tmp_path / "server"
    settings = dest / "profiles" / "Takaro" / "TakaroConfig.txt"
    settings.parent.mkdir(parents=True)
    settings.write_text("REGISTRATION_TOKEN=x\n")
    mod = dest / "TakaroArma3Mod" / "@takaro"
    mod.mkdir(parents=True)
    (mod / "takaro_x64.so").write_bytes(b"old")

    adapter_for(GAME).after_deploy(dest, COMPONENT, _zip(tmp_path / ARTIFACT, _entries()))

    assert (mod / "takaro_x64.so").read_bytes() == b"so"
    assert (mod / "addons/takaro_server.pbo").read_bytes() == b"pbo"
    assert settings.read_text() == "REGISTRATION_TOKEN=x\n"


@pytest.mark.parametrize(
    ("extra", "missing"),
    [
        ({"../evil.so": b"x"}, None),
        ({"server.cfg": b"x"}, None),
        ({}, "@takaro/takaro_x64.dll"),
        ({"@takaro/takaro-target.json": b"not json"}, None),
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
