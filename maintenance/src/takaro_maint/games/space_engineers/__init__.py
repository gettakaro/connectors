"""The Space Engineers adapter: the stock Windows dedicated server with the connector as a server plugin.

The server is a plain Steam depot install (app 298740, anonymous, a Windows build that also runs
under Wine) and stays untouched. The connector is ``Takaro.SpaceEngineers.dll``, a
``VRage.Plugins.IPlugin`` the dedicated server loads from the ``<Plugins>`` list in
``SpaceEngineers-Dedicated.cfg``; the plugin holds the Takaro WebSocket itself. The release zip
holds one ``Takaro/`` folder. No server runs in a container here, so the target claims
``contract`` and the workflow passes ``runtime: false``.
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

GAME_ID = "space-engineers"
DIST_ROOT = "games/space-engineers/_data/dist"
BUILD_SCRIPT = "games/space-engineers/scripts/build-release.sh"
SERVER_BINARY = "DedicatedServer64/SpaceEngineersDedicated.exe"

MOD_DIR = "Takaro"
#: The entries a release zip must carry; without them the server would have no plugin to load.
REQUIRED_ENTRIES = (
    f"{MOD_DIR}/Takaro.SpaceEngineers.dll",
    f"{MOD_DIR}/takaro-target.json",
)
#: Top-level names a release zip may write into the install directory.
ALLOWED_TOP = (MOD_DIR,)
#: Operator and connector state the plugin reads or writes in a Takaro folder (the server's data
#: folder, or the plugin folder for TakaroConfig.txt); a release never carries or replaces them.
STATE_FILES = ("TakaroConfig.txt", "players.json", "bans.json", "identity.txt")
STATE_DIRS = ("Logs",)
#: The server runs on Windows, where names differ in case only are the same file.
_STATE_FILES_FOLDED = frozenset(name.casefold() for name in STATE_FILES)
_STATE_DIRS_FOLDED = frozenset(name.casefold() for name in STATE_DIRS)

# The dedicated server log banner: "2026-12-10 09:26:19.202 - Thread:   1 ->  App Version: 01_211_019",
# the game version 1.211.019 written with underscores and a zero-padded major.
_VERSION = re.compile(r"App Version: (?P<major>[0-9]+)_(?P<minor>[0-9]+)_(?P<patch>[0-9]+)")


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


def _extract_all_or_nothing(archive: Any, install_dir: Path) -> None:
    """Write every file of the zip under ``install_dir``, or leave the old files as they were.

    Staged files sit beside their destination, so each swap is a rename on one disk and the
    server never loads half a file.
    """
    created: list[Path] = []
    staged: list[tuple[Path, Path]] = []
    swapped: list[tuple[Path, Path | None]] = []
    try:
        for member in archive.infolist():
            if member.is_dir():
                continue
            destination = install_dir / member.filename
            missing = [parent for parent in (destination.parent, *destination.parent.parents) if not parent.exists()]
            destination.parent.mkdir(parents=True, exist_ok=True)
            created.extend(reversed(missing))
            with tempfile.NamedTemporaryFile(dir=destination.parent, prefix=".takaro-new-", delete=False) as handle:
                staged.append((Path(handle.name), destination))
                handle.write(archive.read(member))
            os.chmod(handle.name, 0o644)
        for source, destination in staged:
            backup: Path | None = None
            if destination.exists():
                with tempfile.NamedTemporaryFile(dir=destination.parent, prefix=".takaro-old-", delete=False) as handle:
                    backup = Path(handle.name)
                try:
                    os.replace(destination, backup)
                except BaseException:
                    backup.unlink(missing_ok=True)
                    raise
            swapped.append((destination, backup))
            os.replace(source, destination)
    except BaseException:
        for destination, backup in reversed(swapped):
            try:
                if backup is not None:
                    os.replace(backup, destination)
                else:
                    destination.unlink(missing_ok=True)
            except OSError as error:
                output.error(f"could not restore {destination}: {error}")
        for source, _ in staged:
            source.unlink(missing_ok=True)
        for directory in reversed(created):
            try:
                directory.rmdir()
            except OSError:
                pass
        raise
    for _, backup in swapped:
        if backup is not None:
            backup.unlink(missing_ok=True)


class SpaceEngineersAdapter(BaseAdapter):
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
            version = f"{int(match.group('major'))}.{match.group('minor')}.{match.group('patch')}"
            return {"gameVersion": version, "loader": "vrage-plugins", "loaderVersion": None}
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
        """Nothing runs here: the Windows server is not booted by the release pipeline."""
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
        """Unpack the zip into the component's ``installDir``, all files or none, keeping the operator's state.

        The zip is checked completely before anything is written: every entry stays under
        ``Takaro/``, the required files are present, and no entry would replace the operator's
        config, identity, the player or ban records, or the connector's logs (names compared
        without case, as on Windows). Every file is staged beside its destination first; then the
        staged files replace the old ones, each old file kept aside until all are in place, and a
        failure on the way puts the old files back. Stop the server first: it
        loads the plugins listed in SpaceEngineers-Dedicated.cfg at startup only, and the operator
        lists ``<installDir>/Takaro/Takaro.SpaceEngineers.dll`` there.
        """
        role = str(component["role"])
        if role != "mod":
            raise ConflictError(f"Space Engineers ships one component, mod; refusing role '{role}'")
        install_dir = dest / paths.safe_relative(component["installDir"], field="components[].installDir")
        with open_zip(artifact) as archive:
            names = [name for name in archive.namelist() if name.rstrip("/")]
            for name in names:
                relative = name.rstrip("/")
                paths.safe_relative(relative, field="artifact zip entry")
                parts = relative.split("/")
                if parts[0] not in ALLOWED_TOP:
                    raise ConflictError(f"{artifact.name} holds '{name}' outside {ALLOWED_TOP}; nothing was extracted")
                inside = parts[1:]
                first = inside[0].casefold() if inside else ""
                if inside and (first in _STATE_DIRS_FOLDED or len(inside) == 1 and first in _STATE_FILES_FOLDED):
                    raise ConflictError(f"{artifact.name} carries operator state '{name}'; nothing was extracted")
            missing = [entry for entry in REQUIRED_ENTRIES if entry not in names]
            if missing:
                raise ConflictError(f"{artifact.name} is missing {', '.join(missing)}; nothing was extracted")
            install_dir.mkdir(parents=True, exist_ok=True)
            _extract_all_or_nothing(archive, install_dir)
        stamp = install_dir / MOD_DIR / "takaro-target.json"
        try:
            version = json.loads(stamp.read_text(encoding="utf-8")).get("connectorVersion")
        except (OSError, json.JSONDecodeError):
            version = None
        if version:
            output.info(f"unpacked the Takaro plugin {version} into {component['installDir']}/")


GAME = SpaceEngineersAdapter()
