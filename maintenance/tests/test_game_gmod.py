"""The Garry's Mod targets: catalog, resolution, artifact naming, deploy.

The server is a Steam depot install (app 4020, Linux or Windows); the connector is the Lua addon
addons/takaro plus the gwsockets and enginespew modules, shipped as one zip per platform that
mirrors the server's garrysmod/ folder. No runtime image runs this server, so the targets claim
``contract`` and the workflow passes ``runtime: false``.
"""

from __future__ import annotations

import json
import zipfile
from pathlib import Path
from typing import Any

import pytest

from takaro_maint.exit_codes import ConflictError, UsageError
from takaro_maint.games import adapter_for

GAME = "gmod"
BUILD = 27128718
TARGETS = (f"linux-{BUILD}", f"windows-{BUILD}")
VERSION = "0.1.0-dev.abc1234"
MAIN = "addons/takaro/lua/autorun/server/takaro.lua"
STAMP = "addons/takaro/takaro-target.json"
LOADER = "addons/takaro/lua/takaro/loader.lua"

REPO_ROOT = Path(__file__).resolve().parents[2]
WORKFLOW = REPO_ROOT / ".github" / "workflows" / "gmod.yml"


def record(target: str) -> dict[str, Any]:
    path = REPO_ROOT / "catalog" / GAME / "targets" / f"{target}.json"
    return json.loads(path.read_text(encoding="utf-8"))  # type: ignore[no-any-return]


def test_catalog_validate_accepts_both_targets(run: Any) -> None:
    code, payload, _ = run("catalog", "validate")

    assert code == 0, payload
    for target in TARGETS:
        rows = [check for check in payload["checks"] if check["file"].endswith(f"{target}.json")]
        assert rows
        assert all(check["status"] == "pass" for check in rows), rows


@pytest.mark.parametrize(
    ("target", "binary", "archs"),
    [(TARGETS[0], "srcds_linux", ("linux", "linux64")), (TARGETS[1], "srcds.exe", ("win32", "win64"))],
)
def test_the_pins_are_exact(target: str, binary: str, archs: tuple[str, str]) -> None:
    document = record(target)
    server = document["inputs"]["server"]

    assert (server["app"], server["branch"], server["buildid"]) == (4020, "public", BUILD)
    assert server["os"] == document["platform"] == target.split("-")[0]
    assert server["credentials"] is None
    assert len(server["files"][binary]["sha256"]) == 64
    modules = ("gwsockets", "enginespew")
    assert set(document["build"]["deps"]) == {f"{m}-{suffix}" for m in modules for suffix in (*archs, "license")}
    assert all(len(dep["sha256"]) == 64 for dep in document["build"]["deps"].values())
    assert "garrysmod/data/takaro/**" in document["preserve"]


def test_the_targets_claim_contract() -> None:
    assert all(record(target)["verification"]["required"] == "contract" for target in TARGETS)
    text = WORKFLOW.read_text(encoding="utf-8")
    assert "runtime: false" in text
    assert "scripts/release-params.sh gmod" in text


@pytest.mark.parametrize("target", TARGETS)
def test_resolve_names_the_artifact_and_build_inputs(run: Any, target: str) -> None:
    code, payload, err = run("targets", "resolve", "--game", GAME, "--target", target, "--prefix", "GMOD")

    assert code == 0, err
    env = adapter_for(GAME).env(payload, "GMOD")
    assert env["GMOD_PLATFORM"] == target.split("-")[0]
    assert env["GMOD_ARTIFACT_ADDON"] == f"takaro-gmod-{target}-{{version}}.zip"
    arch = "LINUX64" if "linux" in target else "WIN64"
    assert env[f"GMOD_DEP_GWSOCKETS_{arch}_URL"].endswith(f"/gmsv_gwsockets_{arch.lower()}.dll")


def test_the_status_output_is_the_runtime_identity() -> None:
    parsed = adapter_for(GAME).parse_runtime_identity("version : 2026.04.29/24 10253 secure")

    assert parsed == {"gameVersion": "2026.04.29", "loader": "lua", "loaderVersion": None}


# -- deploy ---------------------------------------------------------------------------------

ARTIFACT = f"takaro-gmod-{TARGETS[0]}-{VERSION}.zip"
COMPONENT = {"role": "addon", "artifact": ARTIFACT, "installDir": "garrysmod"}


def _zip(path: Path, entries: dict[str, bytes]) -> Path:
    with zipfile.ZipFile(path, "w") as archive:
        for name, data in entries.items():
            archive.writestr(name, data)
    return path


def _release_entries() -> dict[str, bytes]:
    return {
        MAIN: b"new",
        LOADER: b"loader",
        "addons/takaro/lua/takaro/protocol.lua": b"protocol",
        STAMP: json.dumps({"connectorVersion": VERSION}).encode(),
        "lua/bin/gmsv_gwsockets_linux.dll": b"ws",
        "lua/bin/gmsv_enginespew_linux.dll": b"spew",
    }


def test_deploy_unpacks_over_garrysmod_and_leaves_the_state_alone(tmp_path: Path) -> None:
    root = tmp_path / "server" / "garrysmod"
    (root / "data/takaro").mkdir(parents=True)
    (root / "data/takaro/config.txt").write_text("REGISTRATION_TOKEN=x\n")
    (root / MAIN).parent.mkdir(parents=True)
    (root / MAIN).write_bytes(b"old")

    adapter_for(GAME).after_deploy(tmp_path / "server", COMPONENT, _zip(tmp_path / ARTIFACT, _release_entries()))

    assert (root / MAIN).read_bytes() == b"new"
    assert (root / "lua/bin/gmsv_gwsockets_linux.dll").read_bytes() == b"ws"
    assert (root / "data/takaro/config.txt").read_text() == "REGISTRATION_TOKEN=x\n"


@pytest.mark.parametrize(
    ("extra", "missing"),
    [
        ({"../evil.dll": b"x"}, None),
        ({"cfg/server.cfg": b"rcon_password x"}, None),
        ({"addons/other/lua/autorun/x.lua": b"x"}, None),
        ({"lua/bin/gmsv_other_linux.dll": b"x"}, None),
        ({"data/takaro/config.txt": b"REGISTRATION_TOKEN="}, None),
        ({}, MAIN),
        ({}, STAMP),
        ({}, LOADER),
        ({}, "lua/bin/gmsv_gwsockets_linux.dll"),
        ({STAMP: b"not json"}, None),
    ],
)
def test_deploy_refuses_a_zip_that_escapes_carries_state_or_is_incomplete(
    tmp_path: Path, extra: dict[str, bytes], missing: str | None
) -> None:
    entries = {**_release_entries(), **extra}
    if missing:
        del entries[missing]
    dest = tmp_path / "server"

    with pytest.raises((ConflictError, UsageError)):
        adapter_for(GAME).after_deploy(dest, COMPONENT, _zip(tmp_path / ARTIFACT, entries))

    assert not (dest / "garrysmod").exists(), "nothing may be written before the zip is checked"
