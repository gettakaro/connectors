"""A newer Steam branch head closes the issues its older builds left open."""

from __future__ import annotations

from typing import Any

from fake_github import FakeGitHub
from takaro_maint.github import GitHub
from takaro_maint.providers.base import Observation
from takaro_maint.tracker import identity, issues


def _observation(rev: str, *, provider: str = "steam", branch: str = "public") -> Observation:
    return Observation(
        provider=provider,
        component="tf2",
        branch=branch,
        rev=rev,
        kind="game",
        identity=identity.canonical(provider, "tf2", branch, rev),
        observed_at="2026-12-14T00:00:00Z",
    )


def _issue(number: int, rev: str, *, kind: str = "support", state: str = "detected", **marker: str) -> dict[str, Any]:
    fields = {"kind": kind, "provider": "steam", "component": "tf2", "branch": "public", "rev": rev, **marker}
    body = f"{identity.render_marker(fields)}\n\nbody\n\n<!-- takaro-maint:state={state} -->\n"
    return {"number": number, "state": "open", "labels": [{"name": identity.LABEL}], "body": body}


def _retire(
    fake: FakeGitHub, observation: Observation, kind: str, number: int | None, publish: bool = True
) -> list[int]:
    client = GitHub("o/r", "token-for-tests", fake.api_url)
    return issues.retire_older_heads(client, observation, kind, number, issues.LookupCache(), publish=publish)


def test_a_newer_head_closes_older_open_builds_of_the_same_branch() -> None:
    with FakeGitHub() as fake:
        fake.issues = [
            _issue(1, "100.aaaa+public"),
            _issue(2, "200.bbbb+public"),
            _issue(3, "300.cccc+public"),
            _issue(4, "100.aaaa+prerelease", branch="prerelease"),
            _issue(5, "150.dddd+public", state="implementation-pr"),
            _issue(6, "120.eeee+public", component="rust"),
            _issue(7, "110.ffff+public", kind="branch-review"),
        ]
        closed = _retire(fake, _observation("300.cccc+public"), "support", 3)

        assert closed == [1, 2]
        by_number = {issue["number"]: issue for issue in fake.issues}
        for number in (1, 2):
            assert by_number[number]["state"] == "closed"
            assert by_number[number]["state_reason"] == "not_planned"
        for number in (3, 4, 5, 6, 7):
            assert by_number[number]["state"] == "open"
        assert [comment["issue"] for comment in fake.comments] == [1, 2]
        assert "Superseded by #3" in fake.comments[0]["body"]


def test_branch_reviews_are_retired_by_their_own_kind() -> None:
    with FakeGitHub() as fake:
        fake.issues = [
            _issue(1, "100.aaaa+valve-ds", kind="branch-review", branch="valve-ds", state="review"),
            _issue(2, "200.bbbb+valve-ds", kind="branch-review", branch="valve-ds", state="review"),
        ]
        assert _retire(fake, _observation("200.bbbb+valve-ds", branch="valve-ds"), "branch-review", 2) == [1]


def test_a_dry_run_writes_nothing() -> None:
    with FakeGitHub() as fake:
        fake.issues = [_issue(1, "100.aaaa+public"), _issue(2, "200.bbbb+public")]
        assert _retire(fake, _observation("200.bbbb+public"), "support", 2, publish=False) == [1]
        assert fake.writes == 0


def test_only_steam_heads_retire_anything() -> None:
    """Mojang and Hytale keep every release downloadable: an older release stays a target."""
    with FakeGitHub() as fake:
        fake.issues = [_issue(1, "100", provider="mojang")]
        assert _retire(fake, _observation("200", provider="mojang"), "support", None) == []
        assert fake.issues[0]["state"] == "open"
