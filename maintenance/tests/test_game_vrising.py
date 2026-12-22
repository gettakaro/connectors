"""The V Rising target: catalog, resolution, artifact naming, deploy.

The server is a Windows Steam depot install (anonymous); the connector is a BepInEx IL2CPP plugin, shipped as
one zip that mirrors BepInEx/plugins (a single TakaroVRising/ folder). No runtime image runs this server, so
the target claims ``contract`` and the workflow passes ``runtime: false``.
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

GAME = "vrising"
TARGET = "windows-27503232"
APP = 1829350
DEPOT = "1829351"
MANIFEST = "3415963866624692968"
VERSION = "0.1.0-dev.abc1234"
ARTIFACT = f"takaro-vrising-{TARGET}-{VERSION}.zip"
MOD = "TakaroVRising"

REPO_ROOT = Path(__file__).resolve().parents[2]
TARGET_PATH = REPO_ROOT / "catalog" / GAME / "targets" / f"{TARGET}.json"
WORKFLOW = REPO_ROOT / ".github" / "workflows" / "vrising.yml"


def record() -> dict[str, Any]:
    return json.loads(TARGET_PATH.read_text(encoding="utf-8"))  # type: ignore[no-any-return]


def resolve(run: Any) -> dict[str, Any]:
    code, payload, err = run("targets", "resolve", "--game", GAME, "--target", TARGET, "--prefix", "VRISING")
    assert code == 0, err
    return dict(payload)


def test_catalog_validate_accepts_the_vrising_target(run: Any) -> None:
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

    assert (server["app"], server["branch"], server["buildid"], server["os"]) == (APP, "public", 27503232, "windows")
    assert server["depots"][DEPOT]["manifest"] == MANIFEST
    assert server["credentials"] is None
    assert server["files"]["VRisingServer.exe"]["sha256"]


def test_the_build_pins_the_interop_inputs_and_packages_by_hash() -> None:
    document = record()
    files = document["inputs"]["server"]["files"]
    build = document["build"]

    assert build["references"] == ["GameAssembly.dll", "VRisingServer_Data/il2cpp_data/Metadata/global-metadata.dat"]
    assert all(len(files[selector]["sha256"]) == 64 for selector in build["references"])
    assert set(build["deps"]) == {"bepinex-pack", "unity-libs", "Newtonsoft.Json", "Mono.Cecil"}
    assert all(len(dep["sha256"]) == 64 for dep in build["deps"].values())
    assert document["default"] is True
    assert build["toolchain"]["image"] == "mcr.microsoft.com/dotnet/sdk"


def test_the_target_claims_contract_and_keeps_operator_state() -> None:
    document = record()

    assert document["verification"]["required"] == "contract"
    assert [component["role"] for component in document["components"]] == ["plugin"]
    assert document["components"][0]["installDir"] == "BepInEx/plugins"
    # The operator's BepInEx pack is not part of the Steam depot; an install has to keep it and the plugin state in it.
    assert {"BepInEx/", "dotnet/", "winhttp.dll", "doorstop_config.ini"} <= set(document["preserve"])
    text = WORKFLOW.read_text(encoding="utf-8")
    assert "runtime: false" in text
    assert "scripts/release-params.sh vrising" in text


def test_resolve_names_the_artifact_and_build_inputs(run: Any) -> None:
    payload = resolve(run)

    assert payload["artifactFileNames"]["plugin"] == f"takaro-vrising-{TARGET}-{{version}}.zip"
    env = adapter_for(GAME).env(payload, "VRISING")
    assert env["VRISING_STEAM_BUILDID"] == "27503232"
    assert env["VRISING_ARTIFACT_PLUGIN"] == f"takaro-vrising-{TARGET}-{{version}}.zip"
    assert env["VRISING_TOOLCHAIN"].startswith("mcr.microsoft.com/dotnet/sdk:8.0.425-bookworm-slim@sha256:")
    assert env["VRISING_DEP_BEPINEX_PACK_URL"].startswith("https://thunderstore.io/package/download/BepInEx/")
    assert env["VRISING_DEP_UNITY_LIBS_COORDINATE"].endswith(":2022.3.58f1")


@pytest.mark.parametrize(
    ("line", "parsed"),
    [
        (
            "VRisingServer: v1.1.16.0-r104769-b10 (202612181032)",
            {"gameVersion": "1.1.16.0", "loader": "bepinex", "loaderVersion": None},
        ),
        ("[Server] Startup Completed", None),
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
        f"{MOD}/TakaroVRising.dll": b"dll",
        f"{MOD}/TakaroVRising.Newtonsoft.dll": b"json",
        f"{MOD}/TakaroConfig.txt.example": b"REGISTRATION_TOKEN=\n",
        f"{MOD}/takaro-target.json": json.dumps({"connectorVersion": VERSION}).encode(),
        f"{MOD}/PROVENANCE.txt": b"pinned",
    }


COMPONENT = {"role": "plugin", "artifact": ARTIFACT, "installDir": "BepInEx/plugins"}


def test_deploy_unpacks_into_plugins_and_keeps_the_operator_state(tmp_path: Path) -> None:
    dest = tmp_path / "server"
    mod = dest / "BepInEx/plugins" / MOD
    (mod / "Logs").mkdir(parents=True)
    (mod / "TakaroConfig.txt").write_text("REGISTRATION_TOKEN=x\n")
    (mod / "bans.json").write_text("{}")
    (mod / "Logs/takaro.log").write_text("old log")
    (mod / "TakaroVRising.dll").write_bytes(b"old")

    adapter_for(GAME).after_deploy(dest, COMPONENT, _zip(tmp_path / ARTIFACT, _release_entries()))

    assert (mod / "TakaroVRising.dll").read_bytes() == b"dll"
    assert (mod / "TakaroConfig.txt").read_text() == "REGISTRATION_TOKEN=x\n"
    assert (mod / "bans.json").read_text() == "{}"
    assert (mod / "Logs/takaro.log").read_text() == "old log"


@pytest.mark.parametrize(
    ("extra", "missing"),
    [
        ({"../evil.dll": b"x"}, None),
        ({"OtherPlugin/evil.dll": b"x"}, None),
        ({f"{MOD}/TakaroConfig.txt": b"REGISTRATION_TOKEN=leak"}, None),
        ({f"{MOD}/bans.json": b"{}"}, None),
        ({f"{MOD}/TAKAROCONFIG.TXT": b"REGISTRATION_TOKEN=leak"}, None),
        ({f"{MOD}/Logs/takaro.log": b"log"}, None),
        ({}, f"{MOD}/TakaroVRising.dll"),
        ({}, f"{MOD}/TakaroVRising.Newtonsoft.dll"),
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

    assert not (dest / "BepInEx/plugins" / MOD).exists(), "nothing may be written before the zip is checked"


def test_deploy_refuses_another_role(tmp_path: Path) -> None:
    with pytest.raises(ConflictError):
        adapter_for(GAME).after_deploy(
            tmp_path, {**COMPONENT, "role": "mod"}, _zip(tmp_path / ARTIFACT, _release_entries())
        )
