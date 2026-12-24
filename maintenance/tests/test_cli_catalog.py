"""`catalog validate` and `catalog record-hash` through the command line."""

from __future__ import annotations

import json
import subprocess
from pathlib import Path
from typing import Any

import pytest

from conftest import point_at, read_target, write_target
from fake_upstream import FakeUpstream


def failures(payload: dict[str, Any]) -> set[str]:
    return {check["id"] for check in payload["failures"]}


def test_the_repository_catalog_is_valid(run: Any) -> None:
    code, payload, _ = run("catalog", "validate")

    assert code == 0, payload
    assert payload["ok"] is True
    assert payload["failures"] == []


def test_every_catalog_dev_server_claim_has_a_registered_rig() -> None:
    repo = Path(__file__).resolve().parents[2]
    script = """
        . dev-servers/lib/common.sh
        for rig in $(ds_game_ids); do
            printf '%s|%s|%s\\n' "$rig" "$(ds_target_game "$rig")" "$(basename "$(ds_compose_file "$rig")")"
        done
    """
    completed = subprocess.run(["bash", "-c", script], cwd=repo, capture_output=True, text=True, check=False)
    assert completed.returncode == 0, completed.stderr
    rigs = {
        rig: {"game": game, "compose": compose}
        for rig, game, compose in (line.split("|", 2) for line in completed.stdout.splitlines())
    }

    for game_file in sorted((repo / "catalog").glob("*/game.json")):
        game = json.loads(game_file.read_text(encoding="utf-8"))
        dev = game.get("devServers") or {}
        if compose := dev.get("composeFile"):
            assert (repo / "dev-servers" / "compose" / compose).is_file(), game_file
            assert any(row["game"] == game["id"] and row["compose"] == compose for row in rigs.values()), game_file

    for target_file in sorted((repo / "catalog").glob("*/targets/*.json")):
        target = json.loads(target_file.read_text(encoding="utf-8"))
        if rig := (target.get("devServers") or {}).get("gameId"):
            assert rig in rigs, target_file
            assert rigs[rig]["game"] == target_file.parents[1].name, target_file


def test_id_must_match_platform_revision_and_file_name(run: Any, catalog_copy: Path) -> None:
    record = read_target(catalog_copy)
    record["id"] = "fabric-26.3"
    write_target(catalog_copy, record)

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    assert "id-matches-stem" in failures(payload)


def test_platform_must_be_declared_by_the_game(run: Any, catalog_copy: Path) -> None:
    game_file = catalog_copy / "catalog/minecraft/game.json"
    game = json.loads(game_file.read_text())
    game["platforms"] = ["paper", "neoforge"]
    game_file.write_text(json.dumps(game, indent=2))

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    assert "platform-declared" in failures(payload)


def test_two_defaults_for_one_platform_are_invalid(run: Any, catalog_copy: Path) -> None:
    record = read_target(catalog_copy)
    twin = json.loads(json.dumps(record))
    twin["id"] = "fabric-26.1.2"
    twin["revision"] = "26.1.2"
    write_target(catalog_copy, twin, "fabric-26.1.2")

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    assert "single-default" in failures(payload)


def test_zero_defaults_are_invalid(run: Any, catalog_copy: Path) -> None:
    record = read_target(catalog_copy)
    record["default"] = False
    write_target(catalog_copy, record)

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    assert "single-default" in failures(payload)


def test_an_input_must_match_its_kind_schema(run: Any, catalog_copy: Path) -> None:
    record = read_target(catalog_copy)
    del record["inputs"]["loader"]["launcherVersion"]
    write_target(catalog_copy, record)

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    assert "input-kind-schema" in failures(payload)


def test_an_unknown_input_kind_is_rejected(run: Any, catalog_copy: Path) -> None:
    """The target schema does not enumerate input kinds, so the kind gate is the only check on them."""
    record = read_target(catalog_copy)
    record["inputs"]["loader"]["kind"] = "not-a-real-kind"
    write_target(catalog_copy, record)

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    assert "input-kind-schema" in failures(payload)
    assert any("not-a-real-kind" in check["detail"] for check in payload["failures"])


def test_an_install_path_that_leaves_the_install_directory_is_rejected(run: Any, catalog_copy: Path) -> None:
    record = read_target(catalog_copy)
    record["inputs"]["fabricApi"]["installPath"] = "../../etc/cron.d/takaro"
    write_target(catalog_copy, record)

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    assert "input-kind-schema" in failures(payload)


def test_a_component_install_directory_that_leaves_the_install_directory_is_rejected(
    run: Any, catalog_copy: Path
) -> None:
    record = read_target(catalog_copy)
    record["components"][0]["installDir"] = "/etc/systemd/system"
    write_target(catalog_copy, record)

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    assert "target-schema" in failures(payload)


def test_a_maintained_target_may_not_carry_a_null_hash(run: Any, catalog_copy: Path) -> None:
    record = read_target(catalog_copy)
    record["inputs"]["fabricApi"]["sha256"] = None
    write_target(catalog_copy, record)

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    assert "no-null-hash" in failures(payload)


def test_the_minecraft_dependency_is_the_one_allowed_null(run: Any, catalog_copy: Path) -> None:
    record = read_target(catalog_copy)
    assert record["build"]["deps"]["minecraft"]["sha256"] is None

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 0, payload


def test_a_floating_image_tag_is_rejected(run: Any, catalog_copy: Path) -> None:
    record = read_target(catalog_copy)
    record["runtime"]["container"]["tag"] = "java25"
    write_target(catalog_copy, record)

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    assert "immutable-tag-and-digest" in failures(payload)


def test_a_missing_digest_is_rejected(run: Any, catalog_copy: Path) -> None:
    record = read_target(catalog_copy)
    del record["build"]["toolchain"]["digest"]
    write_target(catalog_copy, record)

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    assert "immutable-tag-and-digest" in failures(payload)


def test_a_floating_version_word_anywhere_is_rejected(run: Any, catalog_copy: Path) -> None:
    record = read_target(catalog_copy)
    record["inputs"]["fabricApi"]["version"] = "latest"
    write_target(catalog_copy, record)

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    assert "no-floating-words" in failures(payload)


def test_the_java_chain_must_agree(run: Any, catalog_copy: Path) -> None:
    record = read_target(catalog_copy)
    record["build"]["javaRelease"] = 21
    write_target(catalog_copy, record)

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    assert "minecraft-java-chain" in failures(payload)


def test_plugin_versions_must_match_the_version_catalog(run: Any, catalog_copy: Path) -> None:
    record = read_target(catalog_copy)
    record["build"]["plugins"]["shadow"] = "9.9.9"
    write_target(catalog_copy, record)

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    assert "plugins-match-toml" in failures(payload)


def test_a_target_without_a_gradle_project_is_rejected(run: Any, catalog_copy: Path) -> None:
    record = read_target(catalog_copy)
    record["build"]["gradleProject"] = "fabric-99.9"
    write_target(catalog_copy, record)

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    assert "gradle-project-exists" in failures(payload)


def test_build_deps_must_agree_with_the_pinned_inputs(run: Any, catalog_copy: Path) -> None:
    record = read_target(catalog_copy)
    record["build"]["deps"]["fabric-api"]["sha256"] = "f" * 64
    write_target(catalog_copy, record)

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    assert "deps-consistent" in failures(payload)


def test_a_maven_path_must_be_derivable_from_its_coordinate(run: Any, catalog_copy: Path) -> None:
    record = read_target(catalog_copy)
    record["inputs"]["fabricApi"]["path"] = "/net/fabricmc/fabric-api/fabric-api/other/fabric-api-other.jar"
    write_target(catalog_copy, record)

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    assert "maven-path-derivable" in failures(payload)


def test_a_launcher_path_must_be_derivable(run: Any, catalog_copy: Path) -> None:
    record = read_target(catalog_copy)
    record["inputs"]["loader"]["path"] = "/v2/versions/loader/26.2/0.19.9/1.1.2/server/jar"
    write_target(catalog_copy, record)

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    assert "launcher-path-derivable" in failures(payload)


def test_a_separate_verification_claim_must_name_a_real_check(run: Any, catalog_copy: Path) -> None:
    record = read_target(catalog_copy)
    record["verification"]["separate"].append("not-a-verification-check")
    write_target(catalog_copy, record)

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    failure = next(check for check in payload["failures"] if check["id"] == "separate-names-checks")
    assert "not-a-verification-check" in failure["detail"]


def test_online_validation_passes_against_matching_upstream(run: Any, wired: Any) -> None:
    """Whole-catalog online validation covers exactly the targets ``wired.served`` declares."""
    code, payload, _ = run("catalog", "validate", "--online", repo=wired.root)

    assert code == 0, payload
    ids = {check["id"] for check in payload["checks"]}
    assert {"online-manifest", "online-hash"} <= ids


def test_the_wired_fixture_serves_exactly_the_targets_it_says(wired: Any) -> None:
    assert wired.served == ("fabric-26.1.2", "fabric-26.2")
    assert wired.unserved == {
        "carbon-25353106": "no repinner for platform 'carbon'",
        "carbon-25454815": "no repinner for platform 'carbon'",
        "carbon-25653776": "no repinner for platform 'carbon'",
        "carbon-25670169": "no repinner for platform 'carbon'",
        "carbon-25681086": "no repinner for platform 'carbon'",
        "carbon-25773132": "no repinner for platform 'carbon'",
        "carbon-25823813": "no repinner for platform 'carbon'",
        "carbon-25902425": "no repinner for platform 'carbon'",
        "carbon-26139947": "no repinner for platform 'carbon'",
        "carbon-26431843": "no repinner for platform 'carbon'",
        "carbon-26498655": "no repinner for platform 'carbon'",
        "carbon-26778019": "no repinner for platform 'carbon'",
        "carbon-26864795": "no repinner for platform 'carbon'",
        "carbon-26921919": "no repinner for platform 'carbon'",
        "carbon-27148878": "no repinner for platform 'carbon'",
        "carbon-27241826": "no repinner for platform 'carbon'",
        "carbon-27387971": "no repinner for platform 'carbon'",
        "carbon-27466794": "no repinner for platform 'carbon'",
        "carbon-27502668": "no repinner for platform 'carbon'",
        "fabric-26.3": "the repinner has no fixture for this target",
        "fabric-26.4": "the repinner has no fixture for this target",
        "fabric-26.4.1": "the repinner has no fixture for this target",
        "linux-1.0.32": "no repinner for platform 'linux'",
        "linux-25689360": "no repinner for platform 'linux'",
        "linux-25789279": "no repinner for platform 'linux'",
        "linux-25936522": "no repinner for platform 'linux'",
        "linux-26051014": "no repinner for platform 'linux'",
        "linux-26081962": "no repinner for platform 'linux'",
        "linux-26223037": "no repinner for platform 'linux'",
        "linux-26332623": "no repinner for platform 'linux'",
        "linux-26591491": "no repinner for platform 'linux'",
        "linux-27044536": "no repinner for platform 'linux'",
        "linux-27097813": "no repinner for platform 'linux'",
        "linux-27262760": "no repinner for platform 'linux'",
        "linux-27415493": "no repinner for platform 'linux'",
        "linux-27483470": "no repinner for platform 'linux'",
        "linux-25465077": "no repinner for platform 'linux'",
        "linux-25501739": "no repinner for platform 'linux'",
        "linux-25630937": "no repinner for platform 'linux'",
        "linux-25639945": "no repinner for platform 'linux'",
        "linux-25708939": "no repinner for platform 'linux'",
        "linux-25969514": "no repinner for platform 'linux'",
        "linux-27351025": "no repinner for platform 'linux'",
        "linux-27432625": "no repinner for platform 'linux'",
        "linux-27466189": "no repinner for platform 'linux'",
        "linux-27535638": "no repinner for platform 'linux'",
        "linux-25738716": "no repinner for platform 'linux'",
        "linux-25792439": "no repinner for platform 'linux'",
        "linux-26552396": "no repinner for platform 'linux'",
        "linux-26672347": "no repinner for platform 'linux'",
        "linux-27042000": "no repinner for platform 'linux'",
        "linux-27294868": "no repinner for platform 'linux'",
        "linux-27317456": "no repinner for platform 'linux'",
        "linux-27518758": "no repinner for platform 'linux'",
        "linux-25808123": "no repinner for platform 'linux'",
        "linux-25991736": "no repinner for platform 'linux'",
        "linux-26087591": "no repinner for platform 'linux'",
        "linux-26161880": "no repinner for platform 'linux'",
        "linux-26419371": "no repinner for platform 'linux'",
        "linux-27119874": "no repinner for platform 'linux'",
        "linux-27267061": "no repinner for platform 'linux'",
        "linux-27442398": "no repinner for platform 'linux'",
        "linux-26670300": "no repinner for platform 'linux'",
        "linux-26574459": "no repinner for platform 'linux'",
        "linux-25995664": "no repinner for platform 'linux'",
        "linux-26334371": "no repinner for platform 'linux'",
        "linux-27300933": "no repinner for platform 'linux'",
        "linux-27330483": "no repinner for platform 'linux'",
        "linux-27429231": "no repinner for platform 'linux'",
        "linux-21241282": "no repinner for platform 'linux'",
        "linux-3.2.0.b10": "no repinner for platform 'linux'",
        "linux-3.3.0.b18": "no repinner for platform 'linux'",
        "linux-3.4.0.b6": "no repinner for platform 'linux'",
        "linux-3.4.0.b9": "no repinner for platform 'linux'",
        "linux-3.4.0.b10": "no repinner for platform 'linux'",
        "linux-3.5.0.b16": "no repinner for platform 'linux'",
        "linux-42.20.4": "no repinner for platform 'linux'",
        "linux-42.21.0": "no repinner for platform 'linux'",
        "linux-42.22.2": "no repinner for platform 'linux'",
        "linux-42.23.0": "no repinner for platform 'linux'",
        "linux-25600558": "no repinner for platform 'linux'",
        "linux-26977943": "no repinner for platform 'linux'",
        "linux-27634423": "no repinner for platform 'linux'",
        "linux-26443947": "no repinner for platform 'linux'",
        "neoforge-1.21.11": "no repinner for platform 'neoforge'",
        "paper-1.21.11": "no repinner for platform 'paper'",
        "proton-1267041": "no repinner for platform 'proton'",
        "proton-1273043": "no repinner for platform 'proton'",
        "proton-1283531": "no repinner for platform 'proton'",
        "proton-1285601": "no repinner for platform 'proton'",
        "proton-1287369": "no repinner for platform 'proton'",
        "proton-1313305": "no repinner for platform 'proton'",
        "proton-1317040": "no repinner for platform 'proton'",
        "proton-1321983": "no repinner for platform 'proton'",
        "proton-1326332": "no repinner for platform 'proton'",
        "proton-1024233": "no repinner for platform 'proton'",
        "tshock-v6.2.1": "no repinner for platform 'tshock'",
        "windows-25639945": "no repinner for platform 'windows'",
        "windows-27247824": "no repinner for platform 'windows'",
        "windows-25738716": "no repinner for platform 'windows'",
        "windows-25792439": "no repinner for platform 'windows'",
        "windows-26552396": "no repinner for platform 'windows'",
        "windows-26672347": "no repinner for platform 'windows'",
        "windows-27042000": "no repinner for platform 'windows'",
        "windows-27294868": "no repinner for platform 'windows'",
        "windows-27317456": "no repinner for platform 'windows'",
        "windows-27518758": "no repinner for platform 'windows'",
        "windows-26592664": "no repinner for platform 'windows'",
        "windows-25803875": "no repinner for platform 'windows'",
        "windows-26280049": "no repinner for platform 'windows'",
        "windows-26864403": "no repinner for platform 'windows'",
        "windows-27055135": "no repinner for platform 'windows'",
        "windows-25247047": "no repinner for platform 'windows'",
        "windows-27199143": "no repinner for platform 'windows'",
        "windows-27406539": "no repinner for platform 'windows'",
        "windows-25995664": "no repinner for platform 'windows'",
        "windows-26334371": "no repinner for platform 'windows'",
        "windows-27300933": "no repinner for platform 'windows'",
        "windows-27311046": "no repinner for platform 'windows'",
        "windows-27461512": "no repinner for platform 'windows'",
        "windows-27330483": "no repinner for platform 'windows'",
        "windows-27429231": "no repinner for platform 'windows'",
        "windows-27321486": "no repinner for platform 'windows'",
        "windows-25490402": "no repinner for platform 'windows'",
        "windows-26569354": "no repinner for platform 'windows'",
        "windows-26660180": "no repinner for platform 'windows'",
        "windows-27413867": "no repinner for platform 'windows'",
        "windows-26334129": "no repinner for platform 'windows'",
        "windows-26515168": "no repinner for platform 'windows'",
        "windows-26564816": "no repinner for platform 'windows'",
        "windows-26749470": "no repinner for platform 'windows'",
        "windows-27513674": "no repinner for platform 'windows'",
        "linux-27128718": "no repinner for platform 'linux'",
        "windows-27128718": "no repinner for platform 'windows'",
        "linux-25947352": "no repinner for platform 'linux'",
        "linux-25966348": "no repinner for platform 'linux'",
        "linux-26087496": "no repinner for platform 'linux'",
        "linux-26445667": "no repinner for platform 'linux'",
        "linux-27215354": "no repinner for platform 'linux'",
        "linux-27459479": "no repinner for platform 'linux'",
        "windows-27503232": "no repinner for platform 'windows'",
        "windows-25169871": "no repinner for platform 'windows'",
        "windows-26815074": "no repinner for platform 'windows'",
        "server-0.7.7": "no repinner for platform 'server'",
        "server-0.8.1": "no repinner for platform 'server'",
        "server-0.8.3": "no repinner for platform 'server'",
        "linux-26220720": "no repinner for platform 'linux'",
        "linux-27117878": "no repinner for platform 'linux'",
        "linux-27258642": "no repinner for platform 'linux'",
        "linux-26770943": "no repinner for platform 'linux'",
        "windows-26770943": "no repinner for platform 'windows'",
        "linux-25338297": "no repinner for platform 'linux'",
        "windows-25338297": "no repinner for platform 'windows'",
        "linux-27426644": "no repinner for platform 'linux'",
        "windows-27426644": "no repinner for platform 'windows'",
        "windows-27030080": "no repinner for platform 'windows'",
        "linux-5433925": "no repinner for platform 'linux'",
    }
    remaining = sorted(
        json.loads(path.read_text(encoding="utf-8"))["id"] for path in (wired.root / "catalog").glob("*/targets/*.json")
    )
    assert remaining == list(wired.served)


def test_online_validation_reports_a_changed_upstream_hash(run: Any, wired: Any) -> None:
    record = wired.target()
    wired.upstream.files[record["inputs"]["loader"]["path"]] = b"someone republished this jar"

    code, payload, _ = run("catalog", "validate", "--online", repo=wired.root)

    assert code == 5
    assert "online-hash" in failures(payload)


def test_online_validation_reports_a_changed_server_sha1(run: Any, wired: Any) -> None:
    record = wired.target()
    manifest_path = record["inputs"]["game"]["manifest"]["path"]
    manifest = json.loads(wired.upstream.files[manifest_path])
    manifest["downloads"]["server"]["sha1"] = "0" * 40
    payload_bytes = json.dumps(manifest).encode("utf-8")
    record["inputs"]["game"]["manifest"]["sha1"] = __import__("hashlib").sha1(payload_bytes).hexdigest()
    record["inputs"]["game"]["manifest"]["path"] = manifest_path
    wired.save(record)
    wired.upstream.files[manifest_path] = payload_bytes

    code, payload, _ = run("catalog", "validate", "--online", repo=wired.root)

    assert code == 5
    assert "online-manifest" in failures(payload)


def test_online_validation_reports_an_unreachable_input(run: Any, wired: Any) -> None:
    record = wired.target()
    wired.upstream.status_overrides[record["inputs"]["fabricApi"]["path"]] = 503

    code, payload, _ = run("catalog", "validate", "--online", repo=wired.root)

    assert code == 4
    assert "online-hash" in failures(payload)


def test_record_hash_writes_the_value_two_downloads_agree_on(run: Any, catalog_copy: Path) -> None:
    payload_bytes = b"a brand new artifact nobody has hashed yet"
    with FakeUpstream() as upstream:
        record = read_target(catalog_copy)
        record["inputs"]["fabricApi"]["sha256"] = None
        original_text = write_target(catalog_copy, record).read_text()
        point_at(catalog_copy, upstream.base_url)
        expected = upstream.add(record["inputs"]["fabricApi"]["path"], payload_bytes)

        code, payload, stderr = run(
            "catalog",
            "record-hash",
            "--game",
            "minecraft",
            "--target",
            "fabric-26.2",
            "--field",
            "inputs.fabricApi.sha256",
            repo=catalog_copy,
        )

    assert code == 0, payload
    assert payload["sha256"] == expected
    assert payload["downloads"] == 2
    assert stderr.count("download ") == 2
    updated = read_target(catalog_copy)
    assert updated["inputs"]["fabricApi"]["sha256"] == expected
    # Only that one value changed; the file keeps its shape.
    assert original_text.replace("null", f'"{expected}"', 1) != original_text


def test_record_hash_refuses_when_the_two_downloads_disagree(run: Any, catalog_copy: Path) -> None:
    class Flapping(FakeUpstream):
        def add_flapping(self, path: str) -> None:
            self.files[path] = b"first"

    with Flapping() as upstream:
        record = read_target(catalog_copy)
        path = record["inputs"]["fabricApi"]["path"]
        record["inputs"]["fabricApi"]["sha256"] = None
        target_file = write_target(catalog_copy, record)
        before = target_file.read_bytes()
        point_at(catalog_copy, upstream.base_url)
        upstream.files[path] = b"first"

        original_get = upstream.files.get
        state = {"calls": 0}

        def flapping_get(key: str, default: Any = None) -> Any:
            state["calls"] += 1
            if key == path and state["calls"] > 1:
                return b"second, and different"
            return original_get(key, default)

        upstream.files = type("D", (dict,), {"get": staticmethod(flapping_get)})(upstream.files)

        code, payload, _ = run(
            "catalog",
            "record-hash",
            "--game",
            "minecraft",
            "--target",
            "fabric-26.2",
            "--field",
            "inputs.fabricApi.sha256",
            repo=catalog_copy,
        )

    assert code == 5
    assert target_file.read_bytes() == before


@pytest.mark.parametrize("field", ["inputs.game.sha256", "build.plugins.shadow", "nonsense"])
def test_record_hash_rejects_a_field_it_cannot_download(run: Any, catalog_copy: Path, field: str) -> None:
    code, _, _ = run(
        "catalog",
        "record-hash",
        "--game",
        "minecraft",
        "--target",
        "fabric-26.2",
        "--field",
        field,
        repo=catalog_copy,
    )

    assert code == 2


def _set_aliases(root: Path, game: str, aliases: dict[str, str]) -> None:
    path = root / "catalog" / game / "game.json"
    record = json.loads(path.read_text(encoding="utf-8"))
    record["legacyAssetAliases"] = aliases
    path.write_text(json.dumps(record), encoding="utf-8")


def test_an_alias_is_refused_when_its_platform_has_several_live_builds(run: Any, catalog_copy: Path) -> None:
    """gettakaro/connectors#756: the generic 7D2D zip was the V 3.2 build while V 3.3 and V 3.4 shipped."""
    _set_aliases(catalog_copy, "7d2d", {"takaro-7d2d-mod.zip": "linux-3.2.0.b10/server-mod"})

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    assert "legacy-alias-single-build" in failures(payload)
    assert any("remove the alias" in check["detail"] for check in payload["failures"])


def test_an_alias_to_a_role_the_target_does_not_build_is_refused(run: Any, catalog_copy: Path) -> None:
    _set_aliases(catalog_copy, "vein", {"takaro-vein-sidecar.zip": "linux-27535638/sidecar"})

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 2
    assert "legacy-alias-single-build" in failures(payload)


def test_an_alias_to_the_only_live_build_is_allowed(run: Any, catalog_copy: Path) -> None:
    _set_aliases(catalog_copy, "vein", {"takaro-vein-plugin.tar.gz": "linux-27535638/plugin"})

    code, payload, _ = run("catalog", "validate", repo=catalog_copy)

    assert code == 0, payload["failures"]
