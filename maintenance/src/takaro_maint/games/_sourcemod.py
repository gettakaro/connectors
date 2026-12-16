"""Shared adapter for the Source-engine connectors built from the generic SourceMod plugin.

Each game (Left 4 Dead 2, Counter-Strike: Source) is a plain Steam depot install that stays
untouched; MetaMod:Source and SourceMod are the operator's, not shipped here. The connector is a
SourceMod plugin ``takaro_<id>.smx`` built from ``games/source-sm`` plus a per-game adapter, with
the two ProjectSky extensions it needs (websocket and json), which hold the Takaro WebSocket in the
server process. The release zip mirrors the server's game folder. No server runs in a container
here, so a target claims ``contract`` and the workflow passes ``runtime: false``.

Team Fortress 2 keeps its own adapter (games/tf2) until it moves onto the shared plugin.
"""

from __future__ import annotations

import json
import os
import re
import subprocess
import tempfile
from pathlib import Path
from typing import Any

from .. import output, paths
from ..exit_codes import OK, BuildFailed, ConflictError
from ..steam import install as steam_install
from .base import BaseAdapter, BuildResult, common_env, open_zip


def _env_key(name: str) -> str:
    return re.sub(r"[^A-Z0-9]+", "_", name.upper()).strip("_")


class SourceModAdapter(BaseAdapter):
    """One Source game served by the shared SourceMod plugin.

    ``game_id`` is the catalog id and the plugin suffix (``takaro_<game_id>``); ``game_name`` is
    for messages; ``version_pattern`` matches the srcds ``version`` output line that carries the
    game version, with a ``version`` group.
    """

    def __init__(self, game_id: str, game_name: str, version_pattern: str) -> None:
        self.id = game_id
        self.game_name = game_name
        self.plugin = f"takaro_{game_id}"
        self.dist_root = f"games/{game_id}/_data/dist"
        self.build_script = f"games/{game_id}/scripts/build-release.sh"
        #: The entries a release zip must carry; without them SourceMod would not load the connector.
        self.required_entries = (
            f"addons/sourcemod/plugins/{self.plugin}.smx",
            "addons/sourcemod/takaro-target.json",
        )
        #: What a release zip may write into the game folder: its own SourceMod files, its identity and
        #: its config template. Anything else (server.cfg, SourceMod's admin config, another plugin) is refused.
        self.allowed_prefixes = (
            f"addons/sourcemod/plugins/{self.plugin}.smx",
            "addons/sourcemod/extensions/",
            "addons/sourcemod/scripting/takaro_",
            "addons/sourcemod/licenses/",
            "addons/sourcemod/takaro-target.json",
            f"addons/sourcemod/data/{self.plugin}_icon.png",
            f"cfg/sourcemod/{self.plugin}.cfg",
        )
        #: Operator state: the config holding the registration token, the connector's ban ledger and its
        #: open-session file.
        self.operator_config = f"cfg/sourcemod/{self.plugin}.cfg"
        self.state_files = (
            f"addons/sourcemod/data/{self.plugin}_bans.txt",
            f"addons/sourcemod/data/{self.plugin}_sessions.txt",
        )
        self._version = re.compile(version_pattern)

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
        match = self._version.search(log_line)
        if match:
            return {"gameVersion": match.group("version"), "loader": "sourcemod", "loaderVersion": None}
        return None

    # -- build ----------------------------------------------------------------
    def artifact_paths(self, resolved: dict[str, Any], version: str, repo_root: Path) -> dict[str, Path]:
        out = repo_root / self.dist_root / resolved["fp16"]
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
        """Run the tracked release script; it compiles inside the pinned image.

        ``toolchain`` and ``gradle_args`` change nothing for a script build; determinism comes
        from ``SOURCE_DATE_EPOCH`` and a clean stage, and is proven by building twice.
        """
        del out, toolchain, gradle_args
        artifacts = self.artifact_paths(resolved, version, repo_root)
        dist = repo_root / self.dist_root / resolved["fp16"]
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
        command = ["bash", str(repo_root / self.build_script), version, str(dist), "--target", str(resolved["id"])]
        output.info(f"building {resolved['id']} {version} (SourceMod spcomp in the pinned image)")
        completed = subprocess.run(
            command, cwd=str(repo_root), capture_output=True, text=True, env=environment, check=False
        )
        log = completed.stdout + completed.stderr
        if completed.returncode != 0:
            output.error(log[-8000:])
            raise BuildFailed(f"{self.build_script} exited {completed.returncode}", target=str(resolved["id"]))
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
        """Unpack the zip over the game folder, file by file, keeping the operator's config and bans.

        The zip is checked completely before anything is written: every entry is one of the
        connector's own paths (``self.allowed_prefixes``), the required files are present, and no entry
        is connector state.
        An existing ``takaro_<id>.cfg`` holds the registration token and is never replaced.
        """
        role = str(component["role"])
        if role != "plugin":
            raise ConflictError(f"{self.game_name} ships one component, plugin; refusing role '{role}'")
        install_dir = dest / paths.safe_relative(component["installDir"], field="components[].installDir")
        with open_zip(artifact) as archive:
            names = [name for name in archive.namelist() if name.rstrip("/")]
            for name in names:
                relative = name.rstrip("/")
                paths.safe_relative(relative, field="artifact zip entry")
                if name.endswith("/"):
                    continue
                if not relative.startswith(self.allowed_prefixes):
                    raise ConflictError(
                        f"{artifact.name} holds '{name}', which a {self.game_name} release never ships; "
                        "nothing was extracted"
                    )
                if relative in self.state_files:
                    raise ConflictError(f"{artifact.name} carries connector state '{name}'; nothing was extracted")
            missing = [entry for entry in self.required_entries if entry not in names]
            if missing:
                raise ConflictError(f"{artifact.name} is missing {', '.join(missing)}; nothing was extracted")
            install_dir.mkdir(parents=True, exist_ok=True)
            for member in archive.infolist():
                if member.is_dir():
                    continue
                destination = install_dir / member.filename
                if member.filename == self.operator_config and destination.exists():
                    output.info(f"kept the existing {self.operator_config}")
                    continue
                destination.parent.mkdir(parents=True, exist_ok=True)
                # Written beside the destination and renamed, so the server never loads half a file.
                with tempfile.NamedTemporaryFile(dir=destination.parent, delete=False) as staged:
                    staged.write(archive.read(member))
                os.chmod(staged.name, 0o644)
                os.replace(staged.name, destination)
        stamp = install_dir / "addons/sourcemod/takaro-target.json"
        try:
            version = json.loads(stamp.read_text(encoding="utf-8")).get("connectorVersion")
        except (OSError, json.JSONDecodeError):
            version = None
        if version:
            output.info(f"unpacked {self.plugin} {version} into {component['installDir']}/")
