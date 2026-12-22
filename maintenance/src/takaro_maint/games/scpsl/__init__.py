"""The SCP: Secret Laboratory adapter: a Linux dedicated server with the connector as a LabAPI plugin.

The server is a plain Steam depot install (app 996560, anonymous) and stays untouched. The connector
is ``Takaro.ScpSl.dll``, loaded by the game's own plugin loader, and holds the Takaro WebSocket
itself. The release zip mirrors the server's ``LabAPI`` folder. No server runs in a container here,
so the target claims ``contract`` and the workflow passes ``runtime: false``.
"""

from __future__ import annotations

import json
import os
import re
import subprocess
import tempfile
from pathlib import Path, PurePosixPath
from typing import Any

from ... import output, paths
from ...exit_codes import OK, BuildFailed, ConflictError
from ...steam import install as steam_install
from ..base import BaseAdapter, BuildResult, common_env, open_zip

GAME_ID = "scpsl"
DIST_ROOT = "games/scpsl/_data/dist"
BUILD_SCRIPT = "games/scpsl/scripts/build-release.sh"
SERVER_BINARY = "SCPSL.x86_64"

#: The entries a release zip must carry; without them the plugin loader would not load the connector.
REQUIRED_ENTRIES = (
    "plugins/global/Takaro.ScpSl.dll",
    "dependencies/global/Newtonsoft.Json.dll",
    "configs/global/Takaro/takaro-target.json",
)
#: Top-level names a release zip may write into LabAPI.
ALLOWED_TOP = ("plugins", "dependencies", "configs")
#: Operator and connector state; a release never carries or replaces it.
STATE_NAMES = ("TakaroConfig.txt", "players.json", "Logs")

# The dedicated server log: "[2026-12-22 12:18:30.384 +01:00] Game version: 14.2.9".
_VERSION = re.compile(r"Game version: (?P<version>[0-9][0-9.]*)")


def _env_key(name: str) -> str:
    return re.sub(r"[^A-Z0-9]+", "_", name.upper()).strip("_")


def _reference_files(resolved: dict[str, Any]) -> list[tuple[str, str]]:
    """``(file name, sha256)`` for every declared server file that build.references names exactly."""
    server = resolved["inputs"]["server"]
    rows: list[tuple[str, str]] = []
    for selector in resolved["build"].get("references", []):
        entry = server["files"].get(selector)
        if entry is None or not entry.get("sha256"):
            raise ConflictError(f"build.references names {selector}, which inputs.server.files does not hash")
        rows.append((PurePosixPath(selector).name, str(entry["sha256"])))
    return rows


class ScpslAdapter(BaseAdapter):
    id = GAME_ID

    # -- description ----------------------------------------------------------
    def env(self, resolved: dict[str, Any], prefix: str) -> dict[str, str]:
        """What the build script and CI read. No ``_JAVA``: nothing here is a JVM."""
        server = resolved["inputs"]["server"]
        depots = ";".join(f"{depot}:{server['depots'][depot]['manifest']}" for depot in sorted(server["depots"]))
        env = {
            **common_env(resolved, prefix),
            f"{prefix}_TOOLCHAIN": str(resolved["toolchainRef"]),
            f"{prefix}_REVISION": str(resolved["revision"]),
            f"{prefix}_PLATFORM": str(resolved["platform"]),
            f"{prefix}_STEAM_APP": str(server["app"]),
            f"{prefix}_STEAM_BRANCH": str(server["branch"]),
            f"{prefix}_STEAM_BUILDID": str(server["buildid"]),
            f"{prefix}_STEAM_DEPOTS": depots,
            f"{prefix}_SERVER_EXE_SHA256": str(server["files"][SERVER_BINARY]["sha256"]),
            f"{prefix}_REFERENCES": ";".join(f"{name}:{sha}" for name, sha in _reference_files(resolved)),
        }
        for role, name in sorted(resolved["artifactFileNames"].items()):
            env[f"{prefix}_ARTIFACT_{_env_key(role)}"] = str(name)
        for name, dep in sorted(resolved["build"]["deps"].items()):
            key = _env_key(name)
            env[f"{prefix}_DEP_{key}_URL"] = str(dep.get("resolvedCoordinate", dep["coordinate"]))
            env[f"{prefix}_DEP_{key}_COORDINATE"] = str(dep["coordinate"])
            env[f"{prefix}_DEP_{key}_SHA256"] = str(dep["sha256"])
        return env

    def preserve_globs(self, resolved: dict[str, Any]) -> list[str]:
        return list(resolved.get("preserve", []))

    def parse_runtime_identity(self, log_line: str) -> dict[str, Any] | None:
        match = _VERSION.search(log_line)
        if match:
            return {"gameVersion": match.group("version"), "loader": "labapi"}
        return None

    # -- build ----------------------------------------------------------------
    def artifact_paths(self, resolved: dict[str, Any], version: str, repo_root: Path) -> dict[str, Path]:
        out = repo_root / DIST_ROOT / resolved["fp16"]
        return {
            component["role"]: out / component["artifact"].replace("{version}", version)
            for component in resolved["components"]
        }

    def build(
        self,
        resolved: dict[str, Any],
        version: str,
        out: Path,
        toolchain: str,
        repo_root: Path,
        gradle_args: list[str] | None = None,
        source_revision: str | None = None,
    ) -> BuildResult:
        """Run the tracked release script; it compiles inside the pinned mono image.

        ``toolchain`` and ``gradle_args`` change nothing for a script build; determinism comes
        from ``csc -deterministic``, ``SOURCE_DATE_EPOCH`` and a clean stage, and is proven by
        building twice.
        """
        del out, toolchain, gradle_args
        artifacts = self.artifact_paths(resolved, version, repo_root)
        dist = repo_root / DIST_ROOT / resolved["fp16"]
        dist.mkdir(parents=True, exist_ok=True)
        # A build that produces nothing must fail, not succeed over the previous build's files.
        for stale in artifacts.values():
            stale.unlink(missing_ok=True)
            stale.with_name(stale.name + ".meta.json").unlink(missing_ok=True)
        environment = dict(os.environ)
        environment["TAKARO_MAINT_REPO_ROOT"] = str(repo_root)
        if source_revision:
            environment["TAKARO_SOURCE_REVISION"] = source_revision
        if "SOURCE_DATE_EPOCH" not in environment:
            stamp = subprocess.run(
                ["git", "-C", str(repo_root), "log", "-1", "--format=%ct"],
                capture_output=True,
                text=True,
                check=False,
            )
            if stamp.returncode == 0 and stamp.stdout.strip().isdigit():
                environment["SOURCE_DATE_EPOCH"] = stamp.stdout.strip()
        command = ["bash", str(repo_root / BUILD_SCRIPT), version, str(dist), "--target", str(resolved["id"])]
        output.info(f"building {resolved['id']} {version} (csc in the pinned mono image)")
        completed = subprocess.run(
            command, cwd=str(repo_root), capture_output=True, text=True, env=environment, check=False
        )
        log = completed.stdout + completed.stderr
        if completed.returncode != 0:
            output.error(log[-8000:])
            raise BuildFailed(f"{BUILD_SCRIPT} exited {completed.returncode}", target=str(resolved["id"]))
        return BuildResult(artifacts=artifacts, log=log)

    # -- runtime --------------------------------------------------------------
    def runtime_env(self, resolved: dict[str, Any], takaro: dict[str, str]) -> dict[str, str]:
        """Nothing runs here: the server is not booted by the release pipeline."""
        del takaro
        return {str(k): str(v) for k, v in resolved["runtime"]["container"].get("env", {}).items()}

    # -- install --------------------------------------------------------------
    def install(self, catalog: Any, target: Any, resolved: dict[str, Any], args: Any) -> int | None:
        """The whole installation is one pinned Steam depot set, so the adapter owns it."""
        del catalog
        dest = Path(args.dest).expanduser().resolve()
        if getattr(args, "rollback", False):
            document = steam_install.rollback(target, dest=dest)
        else:
            document = steam_install.install_exact(
                target,
                dest=dest,
                preserve=self.preserve_globs(resolved),
                cache=paths.cache_dir(),
                log=paths.cache_dir() / "steam" / "logs" / f"{target.game}-{target.id}.log",
                dry_run=bool(getattr(args, "dry_run", False)),
            )
        output.emit("install", True, **document)
        return OK

    # -- deploy ---------------------------------------------------------------
    def after_deploy(self, dest: Path, component: dict[str, Any], artifact: Path) -> None:
        """Unpack the zip into ``LabAPI``, file by file, keeping the operator's state.

        The zip is checked completely before anything is written. Stop the server first: the plugin
        loader reads the DLL at startup only.
        """
        role = str(component["role"])
        if role != "mod":
            raise ConflictError(f"SCP:SL ships one component, mod; refusing role '{role}'")
        install_dir = dest / paths.safe_relative(component["installDir"], field="components[].installDir")
        with open_zip(artifact) as archive:
            names = [name for name in archive.namelist() if name.rstrip("/")]
            for name in names:
                relative = name.rstrip("/")
                paths.safe_relative(relative, field="artifact zip entry")
                parts = relative.split("/")
                if parts[0] not in ALLOWED_TOP:
                    raise ConflictError(f"{artifact.name} holds '{name}' outside {ALLOWED_TOP}; nothing was extracted")
                if any(part in STATE_NAMES for part in parts):
                    raise ConflictError(f"{artifact.name} carries operator state '{name}'; nothing was extracted")
            missing = [entry for entry in REQUIRED_ENTRIES if entry not in names]
            if missing:
                raise ConflictError(f"{artifact.name} is missing {', '.join(missing)}; nothing was extracted")
            for member in archive.infolist():
                if member.is_dir():
                    continue
                destination = install_dir / member.filename
                destination.parent.mkdir(parents=True, exist_ok=True)
                # Written beside the destination and renamed, so the server never loads half a file.
                with tempfile.NamedTemporaryFile(dir=destination.parent, delete=False) as staged:
                    staged.write(archive.read(member))
                os.chmod(staged.name, 0o644)
                os.replace(staged.name, destination)
        stamp = install_dir / "configs/global/Takaro/takaro-target.json"
        try:
            version = json.loads(stamp.read_text(encoding="utf-8")).get("connectorVersion")
        except (OSError, json.JSONDecodeError):
            version = None
        if version:
            output.info(f"unpacked the Takaro plugin {version} into {component['installDir']}/")


GAME = ScpslAdapter()
