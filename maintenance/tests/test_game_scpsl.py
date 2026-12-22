"""The SCP:SL target: catalog, resolution, artifact naming, deploy.

The server is a Linux Steam depot install (anonymous); the connector is a LabAPI plugin, shipped as
one zip that mirrors the LabAPI folder. No runtime image runs this server, so the target claims
``contract`` and the workflow passes ``runtime: false``.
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

GAME = "scpsl"
TARGET = "linux-26443947"
APP = 996560
DEPOT = "996562"
MANIFEST = "7659625077094485178"
VERSION = "0.1.0-dev.abc1234"
ARTIFACT = f"takaro-scpsl-{TARGET}-{VERSION}.zip"
MANAGED = "SCPSL_Data/Managed"
REFERENCES = (
    "Assembly-CSharp.dll",
    "CommandSystem.Core.dll",
    "LabApi.dll",
    "Mirror.dll",
    "UnityEngine.CoreModule.dll",
    "UnityEngine.PhysicsModule.dll",
    "netstandard.dll",
)

REPO_ROOT = Path(__file__).resolve().parents[2]
TARGET_PATH = REPO_ROOT / "catalog" / GAME / "targets" / f"{TARGET}.json"
WORKFLOW = REPO_ROOT / ".github" / "workflows" / "scpsl.yml"


def record() -> dict[str, Any]:
    return json.loads(TARGET_PATH.read_text(encoding="utf-8"))  # type: ignore[no-any-return]


def resolve(run: Any) -> dict[str, Any]:
    code, payload, err = run("targets", "resolve", "--game", GAME, "--target", TARGET, "--prefix", "SCPSL")
    assert code == 0, err
    return dict(payload)


def test_catalog_validate_accepts_the_scpsl_target(run: Any) -> None:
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

    assert (server["app"], server["branch"], server["buildid"], server["os"]) == (APP, "public", 26443947, "linux")
    assert server["depots"][DEPOT]["manifest"] == MANIFEST
    assert server["credentials"] is None
    assert server["files"]["SCPSL.x86_64"]["sha256"]


def test_the_build_compiles_against_exactly_the_six_pinned_server_assemblies() -> None:
    document = record()
    files = document["inputs"]["server"]["files"]
    references = document["build"]["references"]

    assert references == [f"{MANAGED}/{name}" for name in REFERENCES]
    assert all(len(files[selector]["sha256"]) == 64 for selector in references)
    assert document["default"] is True
    assert document["build"]["toolchain"]["image"] == "mono"
    assert document["build"]["deps"]["Newtonsoft.Json"]["coordinate"] == "nuget:Newtonsoft.Json:13.0.3"


def test_the_target_claims_contract_and_keeps_operator_state() -> None:
    document = record()

    assert document["verification"]["required"] == "contract"
    assert [component["role"] for component in document["components"]] == ["mod"]
    assert document["components"][0]["installDir"] == "LabAPI"
    for state in ("TakaroConfig.txt", "players.json", "Logs/"):
        assert f"configs/*/Takaro/{state}" in document["preserve"]
    text = WORKFLOW.read_text(encoding="utf-8")
    assert "runtime: false" in text
    assert "scripts/release-params.sh scpsl" in text


def test_resolve_names_the_artifact_and_build_inputs(run: Any) -> None:
    payload = resolve(run)

    assert payload["artifactFileNames"]["mod"] == f"takaro-scpsl-{TARGET}-{{version}}.zip"
    env = adapter_for(GAME).env(payload, "SCPSL")
    assert env["SCPSL_STEAM_BUILDID"] == "26443947"
    assert env["SCPSL_ARTIFACT_MOD"] == f"takaro-scpsl-{TARGET}-{{version}}.zip"
    assert env["SCPSL_TOOLCHAIN"].startswith("mono:6.12.0.182@sha256:")
    assert [entry.split(":", 1)[0] for entry in env["SCPSL_REFERENCES"].split(";")] == list(REFERENCES)
    assert env["SCPSL_DEP_NEWTONSOFT_JSON_URL"].endswith("newtonsoft.json.13.0.3.nupkg")


@pytest.mark.parametrize(
    ("line", "parsed"),
    [
        ("[2026-12-22 12:18:30.384 +01:00] Game version: 14.2.9", {"gameVersion": "14.2.9", "loader": "labapi"}),
        ("[2026-12-22 12:18:30.395 +01:00] Loading configs...", None),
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
        "plugins/global/Takaro.ScpSl.dll": b"dll",
        "dependencies/global/Newtonsoft.Json.dll": b"json",
        "configs/global/Takaro/TakaroConfig.txt.example": b"REGISTRATION_TOKEN=\n",
        "configs/global/Takaro/takaro-target.json": json.dumps({"connectorVersion": VERSION}).encode(),
        "configs/global/Takaro/PROVENANCE.txt": b"pinned",
    }


COMPONENT = {"role": "mod", "artifact": ARTIFACT, "installDir": "LabAPI"}


def test_deploy_unpacks_into_labapi_and_keeps_the_operator_state(tmp_path: Path) -> None:
    dest = tmp_path / "server"
    config = dest / "LabAPI/configs/global/Takaro"
    (config / "Logs").mkdir(parents=True)
    (config / "TakaroConfig.txt").write_text("REGISTRATION_TOKEN=x\n")
    (config / "players.json").write_text("{}")
    (config / "Logs/takaro.log").write_text("old log")
    plugin = dest / "LabAPI/plugins/global/Takaro.ScpSl.dll"
    plugin.parent.mkdir(parents=True)
    plugin.write_bytes(b"old")

    adapter_for(GAME).after_deploy(dest, COMPONENT, _zip(tmp_path / ARTIFACT, _release_entries()))

    assert plugin.read_bytes() == b"dll"
    assert (config / "TakaroConfig.txt").read_text() == "REGISTRATION_TOKEN=x\n"
    assert (config / "players.json").read_text() == "{}"
    assert (config / "Logs/takaro.log").read_text() == "old log"


@pytest.mark.parametrize(
    ("extra", "missing"),
    [
        ({"../evil.dll": b"x"}, None),
        ({"other/evil.dll": b"x"}, None),
        ({"configs/global/Takaro/TakaroConfig.txt": b"REGISTRATION_TOKEN=leak"}, None),
        ({"configs/global/Takaro/players.json": b"{}"}, None),
        ({"configs/global/Takaro/Logs/takaro.log": b"log"}, None),
        ({}, "plugins/global/Takaro.ScpSl.dll"),
        ({}, "dependencies/global/Newtonsoft.Json.dll"),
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

    assert not (dest / "LabAPI").exists(), "nothing may be written before the zip is checked"


def test_deploy_refuses_another_role(tmp_path: Path) -> None:
    with pytest.raises(ConflictError):
        adapter_for(GAME).after_deploy(
            tmp_path, {**COMPONENT, "role": "plugin"}, _zip(tmp_path / ARTIFACT, _release_entries())
        )
