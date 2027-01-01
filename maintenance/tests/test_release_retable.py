"""`release retable`: a published release's download table is re-rendered from its own record."""

from __future__ import annotations

from pathlib import Path
from typing import Any

import pytest

from fake_github_releases import FakeReleases, serving
from takaro_maint.publish.channels import ASSETS_BEGIN, ASSETS_END
from test_release_assemble import CONNECTOR, REPO, Inputs, assemble_default, build_inputs
from test_release_publish import TAG, publish, stable_draft


@pytest.fixture
def fake(monkeypatch: pytest.MonkeyPatch) -> Any:
    with serving(monkeypatch, REPO) as server:
        yield server


@pytest.fixture
def published(run: Any, fake: FakeReleases, catalog_copy: Path, tmp_path: Path) -> Inputs:
    inputs = build_inputs(run, catalog_copy, tmp_path)
    directory, _, built = assemble_default(run, inputs, tmp_path)
    stable_draft(fake, built.commit)
    code, _, err = publish(run, fake, directory, built.root, "--target-commit", built.commit)
    assert code == 0, err
    return built


def retable(run: Any, fake: FakeReleases, root: Path, *extra: str) -> tuple[int, Any, str]:
    return run(
        "release", "retable", "--tag", TAG, "--connector", CONNECTOR, "--repo", REPO,
        "--api-url", fake.api_url, *extra, repo=root,
    )  # fmt: skip


def _stale(fake: FakeReleases) -> str:
    release = fake.release_for(TAG)
    assert release is not None
    head, _, rest = str(release["body"]).partition(ASSETS_BEGIN)
    _, _, tail = rest.partition(ASSETS_END)
    release["body"] = f"{head}{ASSETS_BEGIN}\nOLD TABLE\n{ASSETS_END}{tail}"
    return str(release["body"])


def test_without_write_nothing_changes(run: Any, fake: FakeReleases, published: Inputs) -> None:
    stale = _stale(fake)

    code, payload, err = retable(run, fake, published.root)

    assert code == 0, err
    assert payload["wouldChange"] is True and payload["changed"] is False
    assert fake.release_for(TAG)["body"] == stale  # type: ignore[index]


def test_write_replaces_only_the_table(run: Any, fake: FakeReleases, published: Inputs) -> None:
    stale = _stale(fake)
    notes_before = stale.split(ASSETS_END, 1)[1]

    code, payload, err = retable(run, fake, published.root, "--write")

    assert code == 0, err
    assert payload["changed"] is True
    body = str(fake.release_for(TAG)["body"])  # type: ignore[index]
    assert "OLD TABLE" not in body
    assert "| your server build | download |" in body
    assert body.split(ASSETS_END, 1)[1] == notes_before

    code, payload, err = retable(run, fake, published.root, "--write")
    assert code == 0, err
    assert payload["wouldChange"] is False
