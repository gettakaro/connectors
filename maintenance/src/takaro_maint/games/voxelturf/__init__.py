"""The Voxel Turf adapter: a Lua mod in the server's ``mods/takaro`` plus the relay program.

The server's Lua has no sockets, so the relay (``takaro-voxelturf``, Windows and Linux) holds the Takaro
WebSocket and talks to the mod over the server's external UDP interface. Nothing is compiled against the
game. Steam serves the dedicated server (app 526340) only to an account that owns Voxel Turf, so the
install needs ``STEAM_USER``, the target claims ``contract`` and the workflow passes ``runtime: false``.
"""

from __future__ import annotations

import json
import os
import re
import subprocess
import tempfile
import zipfile
import zlib
from pathlib import Path
from typing import Any

from ... import output, paths
from ...exit_codes import OK, BuildFailed, ConflictError
from ...steam import install as steam_install
from ..base import BaseAdapter, BuildResult, common_env, open_zip

GAME_ID = "voxelturf"
DIST_ROOT = "games/voxelturf/_data/dist"
BUILD_SCRIPT = "games/voxelturf/scripts/build-release.sh"

RELAY_DIR = "takaro-relay"
STAMP = f"{RELAY_DIR}/takaro-target.json"
#: Files an operator owns once they exist: the relay's settings and the secret it shares with the mod.
KEEP = frozenset({"mods/takaro/scripts/takaro_settings.lua", f"{RELAY_DIR}/TakaroConfig.txt"})
#: Everything a release zip holds.
ENTRIES = frozenset(
    {
        STAMP,
        f"{RELAY_DIR}/takaro-voxelturf.exe",
        f"{RELAY_DIR}/takaro-voxelturf",
        f"{RELAY_DIR}/TakaroConfig.txt.example",
        "mods/takaro/scripts/server_scripts.txt",
        "mods/takaro/scripts/takaro_settings.lua",
        "mods/takaro/scripts/takaro/game.lua",
        "mods/takaro/scripts/takaro/json.lua",
        "mods/takaro/scripts/takaro/link.lua",
        "mods/takaro/scripts/takaro/main.lua",
    }
)

# The server's window title and log carry its build: "Turf-1.9.10".
_VERSION = re.compile(r"Turf-(?P<version>\d+\.\d+\.\d+)")


def _env_key(name: str) -> str:
    return re.sub(r"[^A-Z0-9]+", "_", name.upper()).strip("_")


class VoxelTurfAdapter(BaseAdapter):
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
            return {"gameVersion": match.group("version"), "loader": "voxelturf", "loaderVersion": None}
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
        """Run the tracked release script; it tests inside the pinned image and packages.

        ``toolchain`` and ``gradle_args`` change nothing for a script build; determinism comes
        from ``SOURCE_DATE_EPOCH`` and a clean stage, and is proven by building twice.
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
        output.info(f"building {resolved['id']} {version}")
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
        """Nothing runs here: the server is not booted by the release workflow."""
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
        """Unpack ``mods/takaro`` and ``takaro-relay`` into the install dir; the zip is checked completely first.

        A ``takaro_settings.lua`` that is already there keeps the secret the relay wrote into it, so it is not replaced.
        """
        role = str(component["role"])
        if role != "mod":
            raise ConflictError(f"Voxel Turf ships one component, mod; refusing role '{role}'")
        install_dir = dest / paths.safe_relative(component["installDir"], field="components[].installDir")
        with open_zip(artifact) as archive:
            members = [member for member in archive.infolist() if not member.is_dir()]
            names = {member.filename for member in members}
            if names != ENTRIES or len(members) != len(ENTRIES):
                raise ConflictError(
                    f"{artifact.name} does not hold exactly the files of a release "
                    f"(missing: {sorted(ENTRIES - names)}, unexpected: {sorted(names - ENTRIES)}); "
                    "nothing was extracted"
                )
            try:
                contents = {member.filename: archive.read(member) for member in members}
                version = json.loads(contents[STAMP])["connectorVersion"]
            except (zipfile.BadZipFile, zlib.error, ValueError, KeyError, TypeError) as error:
                raise ConflictError(f"{artifact.name} is damaged ({error}); nothing was extracted") from error
        for name, data in contents.items():
            destination = install_dir / name
            if name in KEEP and destination.exists():
                continue
            destination.parent.mkdir(parents=True, exist_ok=True)
            # Written beside the destination and renamed, so the server never loads half a file.
            with tempfile.NamedTemporaryFile(dir=destination.parent, delete=False) as staged:
                staged.write(data)
            os.chmod(staged.name, 0o755 if name == f"{RELAY_DIR}/takaro-voxelturf" else 0o644)
            os.replace(staged.name, destination)
        output.info(f"unpacked the Takaro mod and relay {version} into {component['installDir']}/")


GAME = VoxelTurfAdapter()
