"""The Unturned target: catalog, resolution, artifact naming, deploy.

The server is a Linux Steam depot install (anonymous); the connector is a plain Unturned module,
shipped as one zip that mirrors Modules (a single Takaro/ folder). No runtime image runs this
server, so the target claims ``contract`` and the workflow passes ``runtime: false``.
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

GAME = "unturned"
TARGET = "linux-26977943"
APP = 1110390
DEPOT = "1110392"
MANIFEST = "8363557102236138875"
VERSION = "0.1.0-dev.abc1234"
ARTIFACT = f"takaro-unturned-{TARGET}-{VERSION}.zip"
MOD = "Takaro"
MANAGED = "Unturned_Headless_Data/Managed"
REFERENCES = (
    "Assembly-CSharp.dll",
    "com.rlabrecque.steamworks.net.dll",
    "Newtonsoft.Json.dll",
    "SDG.NetTransport.dll",
    "UnityEngine.CoreModule.dll",
    "UnityEngine.dll",
)

REPO_ROOT = Path(__file__).resolve().parents[2]
TARGET_PATH = REPO_ROOT / "catalog" / GAME / "targets" / f"{TARGET}.json"
WORKFLOW = REPO_ROOT / ".github" / "workflows" / "unturned.yml"


def record() -> dict[str, Any]:
    return json.loads(TARGET_PATH.read_text(encoding="utf-8"))  # type: ignore[no-any-return]


def resolve(run: Any) -> dict[str, Any]:
    code, payload, err = run("targets", "resolve", "--game", GAME, "--target", TARGET, "--prefix", "UNTURNED")
    assert code == 0, err
    return dict(payload)


def test_catalog_validate_accepts_the_unturned_target(run: Any) -> None:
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


def test_the_steam_pin_is_exact_and_anonymous() -> None:
    server = record()["inputs"]["server"]

    assert (server["app"], server["branch"], server["buildid"], server["os"]) == (APP, "public", 26977943, "linux")
    assert server["depots"][DEPOT]["manifest"] == MANIFEST
    assert server["credentials"] is None
    assert server["files"]["Unturned_Headless.x86_64"]["sha256"]


def test_the_build_compiles_against_exactly_the_six_pinned_server_assemblies() -> None:
    document = record()
    files = document["inputs"]["server"]["files"]
    references = document["build"]["references"]

    assert references == [f"{MANAGED}/{name}" for name in REFERENCES]
    assert all(len(files[selector]["sha256"]) == 64 for selector in references)
    assert document["default"] is True
    assert document["build"]["toolchain"]["image"] == "mono"
    assert document["build"]["deps"]["netstandard.dll"]["coordinate"].startswith("image-file:")


def test_the_target_claims_contract_and_keeps_operator_state() -> None:
    document = record()

    assert document["verification"]["required"] == "contract"
    assert [component["role"] for component in document["components"]] == ["mod"]
    assert document["components"][0]["installDir"] == "Modules"
    assert "Servers/" in document["preserve"]
    for state in ("TakaroConfig.txt", "players.json", "Logs/"):
        assert f"Servers/*/{MOD}/{state}" in document["preserve"]
    assert f"Modules/{MOD}/TakaroConfig.txt" in document["preserve"]
    text = WORKFLOW.read_text(encoding="utf-8")
    assert "runtime: false" in text
    assert "scripts/release-params.sh unturned" in text


def test_resolve_names_the_artifact_and_build_inputs(run: Any) -> None:
    payload = resolve(run)

    assert payload["artifactFileNames"]["mod"] == f"takaro-unturned-{TARGET}-{{version}}.zip"
    env = adapter_for(GAME).env(payload, "UNTURNED")
    assert env["UNTURNED_STEAM_BUILDID"] == "26977943"
    assert env["UNTURNED_ARTIFACT_MOD"] == f"takaro-unturned-{TARGET}-{{version}}.zip"
    assert env["UNTURNED_TOOLCHAIN"].startswith("mono:6.12.0.182@sha256:")
    assert [entry.split(":", 1)[0] for entry in env["UNTURNED_REFERENCES"].split(";")] == list(REFERENCES)
    assert env["UNTURNED_DEP_NETSTANDARD_DLL_COORDINATE"].endswith(":/usr/lib/mono/4.5/Facades/netstandard.dll")


@pytest.mark.parametrize(
    ("line", "parsed"),
    [
        (
            "[2026-12-03 11:39:13] Game version: 3.26.3.16 Engine version: 2022.3.62f3",
            {"gameVersion": "3.26.3.16", "loader": "unity", "loaderVersion": "2022.3.62f3"},
        ),
        ('[2026-12-03 11:39:13] Found 1 module(s):', None),
    ],
)
def test_the_dedicated_server_banner_is_the_runtime_identity(line: str, parsed: dict[str, Any] | None) -> None:
    assert adapter_for(GAME).parse_runtime_identity(line) == parsed


# -- deploy ---------------------------------------------------------------------------------


def _zip(path: Path, entries: dict[str, bytes]) -> Path:
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w") as archive:
        for name, data in entries.items():
            archive.writestr(name, data)
    path.write_bytes(buffer.getvalue())
    return path


def _release_entries() -> dict[str, bytes]:
    return {
        f"{MOD}/Bin/Takaro.Unturned.dll": b"dll",
        f"{MOD}/Takaro.module": b'{"Name": "Takaro"}',
        f"{MOD}/TakaroConfig.txt.example": b"REGISTRATION_TOKEN=\n",
        f"{MOD}/takaro-target.json": json.dumps({"connectorVersion": VERSION}).encode(),
        f"{MOD}/PROVENANCE.txt": b"pinned",
    }


COMPONENT = {"role": "mod", "artifact": ARTIFACT, "installDir": "Modules"}


def test_deploy_unpacks_into_modules_and_keeps_the_operator_state(tmp_path: Path) -> None:
    dest = tmp_path / "server"
    mod = dest / "Modules" / MOD
    (mod / "Logs").mkdir(parents=True)
    (mod / "Bin").mkdir(parents=True)
    (mod / "TakaroConfig.txt").write_text("REGISTRATION_TOKEN=x\n")
    (mod / "players.json").write_text("{}")
    (mod / "Logs/takaro.log").write_text("old log")
    (mod / "Bin/Takaro.Unturned.dll").write_bytes(b"old")

    adapter_for(GAME).after_deploy(dest, COMPONENT, _zip(tmp_path / ARTIFACT, _release_entries()))

    assert (mod / "Bin/Takaro.Unturned.dll").read_bytes() == b"dll"
    assert (mod / "TakaroConfig.txt").read_text() == "REGISTRATION_TOKEN=x\n"
    assert (mod / "players.json").read_text() == "{}"
    assert (mod / "Logs/takaro.log").read_text() == "old log"


@pytest.mark.parametrize(
    ("extra", "missing"),
    [
        ({"../evil.dll": b"x"}, None),
        ({"OtherModule/evil.dll": b"x"}, None),
        ({f"{MOD}/TakaroConfig.txt": b"REGISTRATION_TOKEN=leak"}, None),
        ({f"{MOD}/players.json": b"{}"}, None),
        ({f"{MOD}/Logs/takaro.log": b"log"}, None),
        ({}, f"{MOD}/Bin/Takaro.Unturned.dll"),
        ({}, f"{MOD}/Takaro.module"),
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

    assert not (dest / "Modules" / MOD).exists(), "nothing may be written before the zip is checked"


def test_deploy_refuses_another_role(tmp_path: Path) -> None:
    with pytest.raises(ConflictError):
        adapter_for(GAME).after_deploy(
            tmp_path, {**COMPONENT, "role": "plugin"}, _zip(tmp_path / ARTIFACT, _release_entries())
        )
