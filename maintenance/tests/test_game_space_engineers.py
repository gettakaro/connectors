"""The Space Engineers target: catalog, resolution, artifact naming, deploy.

The server is the stock Windows dedicated server, a Steam depot install (anonymous); the connector
is a server plugin listed under <Plugins> in SpaceEngineers-Dedicated.cfg, shipped as one zip
holding a single Takaro/ folder. No runtime image runs this server, so the target claims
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

GAME = "space-engineers"
TARGET = "windows-26815074"
APP = 298740
DEPOT = "298741"
MANIFEST = "5036187832897832030"
VERSION = "0.1.0-dev.abc1234"
ARTIFACT = f"takaro-space-engineers-{TARGET}-{VERSION}.zip"
MOD = "Takaro"
MANAGED = "DedicatedServer64"
DLL = "Takaro.SpaceEngineers.dll"

REPO_ROOT = Path(__file__).resolve().parents[2]
TARGET_PATH = REPO_ROOT / "catalog" / GAME / "targets" / f"{TARGET}.json"
WORKFLOW = REPO_ROOT / ".github" / "workflows" / "space-engineers.yml"
#: What scripts/build.sh compiles against; the release build must use exactly the same files.
REFERENCES = tuple(
    line.strip()
    for line in (REPO_ROOT / "games" / GAME / "scripts" / "references.txt").read_text(encoding="utf-8").splitlines()
    if line.strip()
)


def record() -> dict[str, Any]:
    return json.loads(TARGET_PATH.read_text(encoding="utf-8"))  # type: ignore[no-any-return]


def resolve(run: Any) -> dict[str, Any]:
    code, payload, err = run("targets", "resolve", "--game", GAME, "--target", TARGET, "--prefix", "SE")
    assert code == 0, err
    return dict(payload)


def test_catalog_validate_accepts_the_space_engineers_target(run: Any) -> None:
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

    assert (server["app"], server["branch"], server["buildid"], server["os"]) == (APP, "public", 26815074, "windows")
    assert server["depots"][DEPOT]["manifest"] == MANIFEST
    assert server["credentials"] is None
    assert server["files"][f"{MANAGED}/SpaceEngineersDedicated.exe"]["sha256"]


def test_the_build_compiles_against_exactly_the_pinned_server_assemblies_build_sh_uses() -> None:
    document = record()
    files = document["inputs"]["server"]["files"]
    references = document["build"]["references"]

    assert references == [f"{MANAGED}/{name}" for name in REFERENCES]
    assert all(len(files[selector]["sha256"]) == 64 for selector in references)
    assert document["default"] is True
    assert document["build"]["toolchain"]["image"] == "mono"
    deps = document["build"]["deps"]
    assert sorted(deps) == ["System.Core.dll", "System.Xml.dll", "System.dll", "facade-netstandard.dll", "mscorlib.dll"]
    assert all(dep["coordinate"].startswith("image-file:6.12.0.182:/usr/lib/mono/") for dep in deps.values())


def test_the_target_claims_contract_and_keeps_operator_state() -> None:
    document = record()

    assert document["verification"]["required"] == "contract"
    assert [component["role"] for component in document["components"]] == ["mod"]
    assert document["components"][0]["installDir"] == "Plugins"
    assert f"Plugins/{MOD}/TakaroConfig.txt" in document["preserve"]
    text = WORKFLOW.read_text(encoding="utf-8")
    assert "runtime: false" in text
    assert "scripts/release-params.sh space-engineers" in text


def test_resolve_names_the_artifact_and_build_inputs(run: Any) -> None:
    payload = resolve(run)

    assert payload["artifactFileNames"]["mod"] == f"takaro-space-engineers-{TARGET}-{{version}}.zip"
    env = adapter_for(GAME).env(payload, "SE")
    assert env["SE_STEAM_BUILDID"] == "26815074"
    assert env["SE_PLATFORM"] == "windows"
    assert env["SE_ARTIFACT_MOD"] == f"takaro-space-engineers-{TARGET}-{{version}}.zip"
    assert env["SE_TOOLCHAIN"].startswith("mono:6.12.0.182@sha256:")
    assert [entry.split(":", 1)[0] for entry in env["SE_REFERENCES"].split(";")] == list(REFERENCES)
    assert env["SE_DEP_MSCORLIB_DLL_COORDINATE"].endswith(":/usr/lib/mono/4.8-api/mscorlib.dll")
    assert env["SE_DEP_FACADE_NETSTANDARD_DLL_COORDINATE"].endswith(":/usr/lib/mono/4.5/Facades/netstandard.dll")


@pytest.mark.parametrize(
    ("line", "parsed"),
    [
        (
            "2026-12-10 09:26:19.202 - Thread:   1 ->  App Version: 01_211_019",
            {"gameVersion": "1.211.019", "loader": "vrage-plugins", "loaderVersion": None},
        ),
        ("2026-12-10 09:26:20.784 - Thread:   1 ->  Environment.Version: .NET Framework 4.8.3761.0", None),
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
        f"{MOD}/{DLL}": b"dll",
        f"{MOD}/TakaroConfig.txt.example": b"REGISTRATION_TOKEN=\n",
        f"{MOD}/takaro-target.json": json.dumps({"connectorVersion": VERSION}).encode(),
        f"{MOD}/PROVENANCE.txt": b"pinned",
    }


COMPONENT = {"role": "mod", "artifact": ARTIFACT, "installDir": "Plugins"}


def test_deploy_unpacks_into_plugins_and_keeps_the_operator_state(tmp_path: Path) -> None:
    dest = tmp_path / "server"
    mod = dest / "Plugins" / MOD
    (mod / "Logs").mkdir(parents=True)
    (mod / "TakaroConfig.txt").write_text("REGISTRATION_TOKEN=x\n")
    (mod / "players.json").write_text("{}")
    (mod / "bans.json").write_text("[]")
    (mod / "Logs/takaro.log").write_text("old log")
    (mod / DLL).write_bytes(b"old")

    adapter_for(GAME).after_deploy(dest, COMPONENT, _zip(tmp_path / ARTIFACT, _release_entries()))

    assert (mod / DLL).read_bytes() == b"dll"
    assert (mod / "TakaroConfig.txt").read_text() == "REGISTRATION_TOKEN=x\n"
    assert (mod / "players.json").read_text() == "{}"
    assert (mod / "bans.json").read_text() == "[]"
    assert (mod / "Logs/takaro.log").read_text() == "old log"


@pytest.mark.parametrize(
    ("extra", "missing"),
    [
        ({"../evil.dll": b"x"}, None),
        ({"OtherModule/evil.dll": b"x"}, None),
        ({f"{MOD}/TakaroConfig.txt": b"REGISTRATION_TOKEN=leak"}, None),
        ({f"{MOD}/players.json": b"{}"}, None),
        ({f"{MOD}/bans.json": b"[]"}, None),
        ({f"{MOD}/Logs/takaro.log": b"log"}, None),
        ({}, f"{MOD}/{DLL}"),
        ({}, f"{MOD}/takaro-target.json"),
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

    assert not (dest / "Plugins" / MOD).exists(), "nothing may be written before the zip is checked"


def test_deploy_refuses_another_role(tmp_path: Path) -> None:
    with pytest.raises(ConflictError):
        adapter_for(GAME).after_deploy(
            tmp_path, {**COMPONENT, "role": "plugin"}, _zip(tmp_path / ARTIFACT, _release_entries())
        )


@pytest.mark.parametrize("name", ["takaroconfig.txt", "PLAYERS.JSON", "Bans.Json", "IDENTITY.TXT", "logs/takaro.log"])
def test_deploy_protects_operator_state_whatever_the_case(tmp_path: Path, name: str) -> None:
    """The server runs on Windows, where TAKAROCONFIG.TXT would overwrite TakaroConfig.txt."""
    dest = tmp_path / "server"

    with pytest.raises(ConflictError):
        adapter_for(GAME).after_deploy(
            dest, COMPONENT, _zip(tmp_path / ARTIFACT, {**_release_entries(), f"{MOD}/{name}": b"x"})
        )

    assert not (dest / "Plugins" / MOD).exists()


def test_a_failure_during_extraction_puts_the_old_files_back(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    dest = tmp_path / "server"
    mod = dest / "Plugins" / MOD
    mod.mkdir(parents=True)
    (mod / DLL).write_bytes(b"old dll")
    (mod / "takaro-target.json").write_text('{"connectorVersion": "old"}')
    (mod / "TakaroConfig.txt").write_text("REGISTRATION_TOKEN=x\n")
    entries = {**_release_entries(), f"{MOD}/sub/extra.txt": b"new"}
    import takaro_maint.games.space_engineers as adapter_module

    real_replace = adapter_module.os.replace

    def failing_replace(source: Any, destination: Any) -> None:
        # The third file goes in after two others were already swapped.
        if Path(destination).name == "PROVENANCE.txt":
            raise OSError("disk full")
        real_replace(source, destination)

    monkeypatch.setattr(adapter_module.os, "replace", failing_replace)
    with pytest.raises(OSError, match="disk full"):
        adapter_for(GAME).after_deploy(dest, COMPONENT, _zip(tmp_path / ARTIFACT, entries))
    monkeypatch.undo()

    assert (mod / DLL).read_bytes() == b"old dll"
    assert (mod / "takaro-target.json").read_text() == '{"connectorVersion": "old"}'
    assert (mod / "TakaroConfig.txt").read_text() == "REGISTRATION_TOKEN=x\n"
    assert sorted(p.name for p in mod.iterdir()) == sorted([DLL, "takaro-target.json", "TakaroConfig.txt"]), (
        "no new, staged or backup file is left behind"
    )
