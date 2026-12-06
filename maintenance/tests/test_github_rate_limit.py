"""A rate-limited GitHub answer waits and retries; search calls are spaced out on the real API."""

from __future__ import annotations

import http.server
import json
import threading
from collections.abc import Iterator
from typing import Any

import pytest

from takaro_maint import github
from takaro_maint.exit_codes import TrackerError


class Scripted:
    """Answers each request with the next scripted (status, headers) step."""

    def __init__(self, *steps: tuple[int, dict[str, str]]) -> None:
        self.steps = list(steps)
        self.paths: list[str] = []


@pytest.fixture
def server() -> Iterator[tuple[Scripted, str]]:
    scripted = Scripted()

    class Handler(http.server.BaseHTTPRequestHandler):
        def log_message(self, *args: object) -> None:  # noqa: A003
            pass

        def do_GET(self) -> None:  # noqa: N802
            scripted.paths.append(self.path)
            status, headers = scripted.steps.pop(0) if scripted.steps else (200, {})
            body = json.dumps({"items": [{"number": 1}]} if status == 200 else {"message": "rate limit"}).encode()
            self.send_response(status)
            for key, value in headers.items():
                self.send_header(key, value)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

    httpd = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    thread = threading.Thread(target=httpd.serve_forever, daemon=True)
    thread.start()
    try:
        yield scripted, f"http://127.0.0.1:{httpd.server_address[1]}"
    finally:
        httpd.shutdown()


def _client(api_url: str, sleeps: list[float]) -> github.GitHub:
    client = github.GitHub("owner/repo", "t0ken-value", api_url)
    client._sleep = sleeps.append  # type: ignore[method-assign]
    client._clock = lambda: 1000.0  # type: ignore[method-assign]
    return client


def test_search_rate_limit_waits_for_reset_and_retries(server: Any) -> None:
    scripted, url = server
    scripted.steps = [(403, {"X-RateLimit-Remaining": "0", "X-RateLimit-Reset": "1030"})]
    sleeps: list[float] = []
    items = _client(url, sleeps).issues_search("label:x")
    assert items == [{"number": 1}]
    assert len(scripted.paths) == 2
    assert sleeps == [31.0]


def test_retry_after_is_honoured(server: Any) -> None:
    scripted, url = server
    scripted.steps = [(429, {"Retry-After": "5"})]
    sleeps: list[float] = []
    assert _client(url, sleeps).issues_search("q") == [{"number": 1}]
    assert sleeps == [5.0]


def test_plain_forbidden_is_not_retried(server: Any) -> None:
    scripted, url = server
    scripted.steps = [(403, {})]
    sleeps: list[float] = []
    with pytest.raises(TrackerError, match="HTTP 403"):
        _client(url, sleeps).issues_search("q")
    assert len(scripted.paths) == 1
    assert sleeps == []


def test_gives_up_after_bounded_retries(server: Any) -> None:
    scripted, url = server
    limited = (403, {"Retry-After": "1"})
    scripted.steps = [limited] * (github.RATE_LIMIT_RETRIES + 1)
    sleeps: list[float] = []
    with pytest.raises(TrackerError, match="HTTP 403"):
        _client(url, sleeps).issues_search("q")
    assert len(scripted.paths) == github.RATE_LIMIT_RETRIES + 1


def test_too_long_a_wait_fails_instead_of_stalling(server: Any) -> None:
    scripted, url = server
    scripted.steps = [(403, {"X-RateLimit-Remaining": "0", "X-RateLimit-Reset": "5000"})]
    sleeps: list[float] = []
    with pytest.raises(TrackerError, match="HTTP 403"):
        _client(url, sleeps).issues_search("q")
    assert sleeps == []


def test_search_calls_are_spaced_on_the_real_api(server: Any) -> None:
    _, url = server
    sleeps: list[float] = []
    client = _client(url, sleeps)
    client.search_interval = github.SEARCH_INTERVAL_SECONDS
    client.issues_search("a")
    client.pulls_search("b")
    assert sleeps == [pytest.approx(github.SEARCH_INTERVAL_SECONDS)]
    assert github.GitHub("owner/repo", "t0ken-value").search_interval == github.SEARCH_INTERVAL_SECONDS
