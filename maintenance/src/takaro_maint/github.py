"""A small GitHub client the maintenance commands share."""

from __future__ import annotations

import json
import os
import re
import shutil
import subprocess
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path
from typing import Any

from . import __version__, output, redact
from .exit_codes import TrackerError

DEFAULT_API_URL = "https://api.github.com"
_LINK_NEXT = re.compile(r'<([^>]+)>;\s*rel="next"')
# GitHub allows an app installation 30 search requests a minute; a scan that searches once per
# observed version outgrows that, so search calls are spaced out and a rate-limit answer waits.
SEARCH_INTERVAL_SECONDS = 2.1
RATE_LIMIT_RETRIES = 3
RATE_LIMIT_MAX_WAIT_SECONDS = 90.0


def _rate_limit_wait(exc: urllib.error.HTTPError, now: float) -> float | None:
    """Seconds to wait before retrying a rate-limited answer, or None when it is no rate limit."""
    if exc.code not in (403, 429):
        return None
    headers = exc.headers
    retry_after = headers.get("Retry-After") if headers else None
    if retry_after and retry_after.strip().isdigit():
        return float(retry_after.strip())
    if headers and headers.get("X-RateLimit-Remaining") == "0":
        reset = headers.get("X-RateLimit-Reset", "")
        if reset.strip().isdigit():
            return max(1.0, float(reset.strip()) - now + 1.0)
        return 60.0
    return None


def resolve_token(explicit: str | None = None) -> str:
    """``--token`` → ``GH_TOKEN`` → ``gh auth token``. Never a CI-only variable."""
    if explicit:
        return explicit
    env_token = os.environ.get("GH_TOKEN")
    if env_token:
        return env_token
    if shutil.which("gh"):
        result = subprocess.run(["gh", "auth", "token"], capture_output=True, text=True, check=False)
        if result.returncode == 0 and result.stdout.strip():
            return result.stdout.strip()
    raise TrackerError("no GitHub token: set GH_TOKEN or run `gh auth login`")


def resolve_repo(explicit: str | None, repo_root: Path) -> str:
    """``--repo`` → ``TAKARO_MAINT_REPO`` → the ``origin`` remote. Never ``GITHUB_REPOSITORY``."""
    if explicit:
        return explicit
    env_repo = os.environ.get("TAKARO_MAINT_REPO")
    if env_repo:
        return env_repo
    result = subprocess.run(
        ["git", "remote", "get-url", "origin"],
        cwd=repo_root,
        capture_output=True,
        text=True,
        check=False,
    )
    url = result.stdout.strip().removesuffix(".git")
    if not url:
        raise TrackerError("no repository: pass --repo or set TAKARO_MAINT_REPO")
    if ":" in url and "//" not in url:
        return url.split(":", 1)[1]
    return "/".join(url.rstrip("/").split("/")[-2:])


class _RateLimited(Exception):
    def __init__(self, error: TrackerError, wait: float) -> None:
        super().__init__(str(error))
        self.error = error
        self.wait = wait


class GitHub:
    """Only the endpoints the maintenance commands actually use."""

    def __init__(self, repo: str, token: str, api_url: str | None = None) -> None:
        # Whatever resolve_token found — --token, GH_TOKEN or gh auth token — is now a secret to hide.
        redact.remember(token)
        self.repo = repo
        self.token = token
        self.api_url = (api_url or os.environ.get("TAKARO_MAINT_GITHUB_API_URL") or DEFAULT_API_URL).rstrip("/")
        self.search_interval = SEARCH_INTERVAL_SECONDS if self.api_url == DEFAULT_API_URL else 0.0
        self._last_search = 0.0
        self._sleep = time.sleep
        self._clock = time.time

    # -- transport ------------------------------------------------------------
    def _request(self, method: str, path: str, body: Any = None, *, raw: bool = False) -> Any:
        if "/search/" in path and self.search_interval > 0:
            gap = self._last_search + self.search_interval - self._clock()
            if gap > 0:
                self._sleep(gap)
            self._last_search = self._clock()
        for attempt in range(RATE_LIMIT_RETRIES + 1):
            try:
                return self._request_once(method, path, body, raw=raw)
            except _RateLimited as limited:
                if attempt == RATE_LIMIT_RETRIES or limited.wait > RATE_LIMIT_MAX_WAIT_SECONDS:
                    raise limited.error from None
                output.debug(f"github: rate limited, retrying in {limited.wait:.0f}s")
                self._sleep(limited.wait)
        raise AssertionError("unreachable")

    def _request_once(self, method: str, path: str, body: Any = None, *, raw: bool = False) -> Any:
        url = path if path.startswith("http") else f"{self.api_url}{path}"
        data = json.dumps(body).encode("utf-8") if body is not None else None
        request = urllib.request.Request(url, data=data, method=method)
        # Unredirected: urllib copies ordinary headers onto a redirected request, cross-host
        # included, so a redirect off the API host would otherwise be handed the bearer token.
        request.add_unredirected_header("Authorization", f"Bearer {self.token}")
        request.add_header("Accept", "application/vnd.github+json")
        request.add_header("X-GitHub-Api-Version", "2022-11-28")
        request.add_header("User-Agent", f"takaro-connectors-maint/{__version__}")
        if data is not None:
            request.add_header("Content-Type", "application/json")
        try:
            with urllib.request.urlopen(request, timeout=60) as response:  # noqa: S310
                payload = response.read()
                link = response.headers.get("Link", "")
        except urllib.error.HTTPError as exc:
            detail = exc.read().decode("utf-8", "replace")[:500]
            error = TrackerError(f"{method} {url} -> HTTP {exc.code}: {detail}")
            wait = _rate_limit_wait(exc, self._clock())
            if wait is not None:
                raise _RateLimited(error, wait) from exc
            raise error from exc
        except urllib.error.URLError as exc:
            raise TrackerError(f"{method} {url} is unreachable: {exc.reason}") from exc
        if raw:
            return payload, link
        if not payload:
            return None, link
        try:
            return json.loads(payload), link
        except json.JSONDecodeError:
            return payload, link

    def get(self, path: str) -> Any:
        return self._request("GET", path)[0]

    def post(self, path: str, body: Any) -> Any:
        return self._request("POST", path, body)[0]

    def patch(self, path: str, body: Any) -> Any:
        return self._request("PATCH", path, body)[0]

    def delete(self, path: str) -> Any:
        return self._request("DELETE", path)[0]

    def paginate(self, path: str) -> list[Any]:
        """Follow ``Link: rel="next"`` until the last page."""
        items: list[Any] = []
        next_path: str | None = path
        while next_path:
            payload, link = self._request("GET", next_path)
            if isinstance(payload, list):
                items.extend(payload)
            else:
                items.append(payload)
            match = _LINK_NEXT.search(link or "")
            next_path = match.group(1) if match else None
            if next_path is not None and not next_path.startswith(f"{self.api_url}/"):
                raise TrackerError(f"refusing to follow a pagination link off {self.api_url}: {next_path}")
        return items

    # -- releases -------------------------------------------------------------
    def release_by_tag(self, tag: str) -> dict[str, Any]:
        return self.get(f"/repos/{self.repo}/releases/tags/{urllib.parse.quote(tag)}")

    def assets(self, release_id: int) -> list[dict[str, Any]]:
        return self.paginate(f"/repos/{self.repo}/releases/{release_id}/assets?per_page=100")

    def delete_asset(self, asset_id: int) -> None:
        self.delete(f"/repos/{self.repo}/releases/assets/{asset_id}")

    # -- issues and pulls -----------------------------------------------------
    def issues_search(self, query: str) -> list[dict[str, Any]]:
        encoded = urllib.parse.quote(f"repo:{self.repo} {query}")
        payload = self.get(f"/search/issues?q={encoded}&per_page=100")
        return list(payload.get("items", []))

    def issues_list(self, state: str = "all", labels: str | None = None) -> list[dict[str, Any]]:
        path = f"/repos/{self.repo}/issues?state={state}&per_page=100"
        if labels:
            path += f"&labels={urllib.parse.quote(labels)}"
        return [item for item in self.paginate(path) if "pull_request" not in item]

    def issue_get(self, number: int) -> dict[str, Any]:
        return self.get(f"/repos/{self.repo}/issues/{number}")

    def issue_create(self, title: str, body: str, labels: list[str] | None = None) -> dict[str, Any]:
        payload: dict[str, Any] = {"title": title, "body": body}
        if labels:
            payload["labels"] = labels
        return self.post(f"/repos/{self.repo}/issues", payload)

    def issue_update(self, number: int, **fields: Any) -> dict[str, Any]:
        return self.patch(f"/repos/{self.repo}/issues/{number}", fields)

    def issue_close(self, number: int, reason: str = "completed") -> dict[str, Any]:
        return self.issue_update(number, state="closed", state_reason=reason)

    def issue_comment(self, number: int, body: str) -> dict[str, Any]:
        return self.post(f"/repos/{self.repo}/issues/{number}/comments", {"body": body})

    def pulls_search(self, query: str) -> list[dict[str, Any]]:
        encoded = urllib.parse.quote(f"repo:{self.repo} is:pr {query}")
        payload = self.get(f"/search/issues?q={encoded}&per_page=100")
        return list(payload.get("items", []))

    def contents(self, path: str, ref: str | None = None) -> dict[str, Any]:
        suffix = f"?ref={urllib.parse.quote(ref)}" if ref else ""
        return self.get(f"/repos/{self.repo}/contents/{urllib.parse.quote(path)}{suffix}")


def client(repo: str | None, token: str | None, api_url: str | None, repo_root: Path) -> GitHub:
    resolved_repo = resolve_repo(repo, repo_root)
    output.debug(f"github: acting on {resolved_repo}")
    return GitHub(resolved_repo, resolve_token(token), api_url)
