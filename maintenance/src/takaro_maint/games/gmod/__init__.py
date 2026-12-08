"""The Garry's Mod adapter: a Lua addon inside the dedicated server (srcds).

The server is a plain Steam depot install (app 4020, Linux or Windows) and stays untouched. The
connector is the server addon ``addons/takaro`` plus two third-party binary modules in ``lua/bin``:
gwsockets, which holds the Takaro WebSocket, and enginespew, which reads the server console. The
release zip mirrors the server's ``garrysmod/`` folder. No server runs in a container here, so the
target claims ``contract`` and the workflow passes ``runtime: false``.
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

GAME_ID = "gmod"
DIST_ROOT = "games/gmod/_data/dist"
BUILD_SCRIPT = "games/gmod/scripts/build-release.sh"

MAIN = "addons/takaro/lua/autorun/server/takaro.lua"
STAMP = "addons/takaro/takaro-target.json"

#: The entries a release zip must carry; without them the server would not load the connector.
REQUIRED_ENTRIES = (MAIN, STAMP, "addons/takaro/lua/takaro/loader.lua", "addons/takaro/lua/takaro/protocol.lua")
#: And at least one build of each module.
REQUIRED_MODULES = ("lua/bin/gmsv_gwsockets_", "lua/bin/gmsv_enginespew_")
#: What a release zip may write into garrysmod/: its own addon and its two modules. Anything else
#: (server.cfg, another addon, the connector's own state in data/takaro) is refused.
ALLOWED_PREFIXES = ("addons/takaro/", "lua/bin/gmsv_gwsockets_", "lua/bin/gmsv_enginespew_")

# The `version` line of the server's status command: "version : 2026.04.29/24 10253 secure".
_VERSION = re.compile(r"version\s*:\s*(?P<version>\d{4}\.\d{2}\.\d{2})/")


def _env_key(name: str) -> str:
    return re.sub(r"[^A-Z0-9]+", "_", name.upper()).strip("_")


class GmodAdapter(BaseAdapter):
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
            return {"gameVersion": match.group("version"), "loader": "lua", "loaderVersion": None}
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
        """Unpack the zip over ``garrysmod/``, file by file; ``data/takaro`` is never touched.

        The zip is checked completely before anything is written: every entry is one of the
        connector's own paths (``ALLOWED_PREFIXES``), the required files are present and all of it
        can be read.
        """
        role = str(component["role"])
        if role != "addon":
            raise ConflictError(f"Garry's Mod ships one component, addon; refusing role '{role}'")
        install_dir = dest / paths.safe_relative(component["installDir"], field="components[].installDir")
        with open_zip(artifact) as archive:
            members = [member for member in archive.infolist() if not member.is_dir()]
            for member in members:
                paths.safe_relative(member.filename, field="artifact zip entry")
                if not member.filename.startswith(ALLOWED_PREFIXES):
                    raise ConflictError(
                        f"{artifact.name} holds '{member.filename}', which a Garry's Mod release never ships; "
                        "nothing was extracted"
                    )
            names = {member.filename for member in members}
            missing = [entry for entry in REQUIRED_ENTRIES if entry not in names]
            missing += [f"{m}*" for m in REQUIRED_MODULES if not any(name.startswith(m) for name in names)]
            if missing:
                raise ConflictError(f"{artifact.name} is missing {', '.join(missing)}; nothing was extracted")
            try:
                contents = {member.filename: archive.read(member) for member in members}
                version = json.loads(contents[STAMP])["connectorVersion"]
            except (zipfile.BadZipFile, zlib.error, ValueError, KeyError, TypeError) as error:
                raise ConflictError(f"{artifact.name} is damaged ({error}); nothing was extracted") from error
            for name, data in contents.items():
                destination = install_dir / name
                destination.parent.mkdir(parents=True, exist_ok=True)
                # Written beside the destination and renamed, so the server never loads half a file.
                with tempfile.NamedTemporaryFile(dir=destination.parent, delete=False) as staged:
                    staged.write(data)
                os.chmod(staged.name, 0o644)
                os.replace(staged.name, destination)
        output.info(f"unpacked the Takaro addon {version} into {component['installDir']}/")


GAME = GmodAdapter()
