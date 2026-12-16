"""Build and test a local mod release, then tag and publish it to origin."""

from __future__ import annotations

import argparse
import json
import re
import shlex
import subprocess
import sys
from dataclasses import dataclass
from enum import Enum
from pathlib import Path
from xml.etree import ElementTree
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parent.parent
PROJECT = ROOT / "SlotGuard.csproj"
TEST_PROJECT = ROOT / "tests/SlotGuard.Tests.csproj"
CONFIGURATION = "Release"
DEFAULT_CONFIG = Path(__file__).with_name("release.json")
DESCRIPTION_FILTER = Path(__file__).with_name("descriptions.lua")


def github_repository_url(remote: str) -> str:
    match = re.fullmatch(
        r"(?:https?://github\.com/|ssh://git@github\.com/|git@github\.com:)"
        r"([\w.-]+/[\w.-]+?)(?:\.git)?/?",
        remote,
        flags=re.ASCII,
    )
    if match is None:
        raise ValueError(f"Expected a GitHub origin URL for description links, got {remote!r}.")
    return f"https://github.com/{match[1]}"


def generate_descriptions() -> None:
    """Render the player guide for each mod site before replacing either output."""
    source = ROOT / "README_PLAYER.md"
    if not source.read_text(encoding="utf-8").strip():
        raise ValueError(f"The player guide is empty: {source}")
    repository = github_repository_url(run("git", "remote", "get-url", "origin", capture=True))
    descriptions: list[tuple[Path, str]] = []
    for filename, writer in (("desc.nexus.txt", "bbcode"), ("desc.7dtd.txt", "gfm")):
        try:
            contents = run(
                "pandoc", str(source), "--from=gfm", f"--to={writer}", "--wrap=none",
                "--fail-if-warnings", f"--lua-filter={DESCRIPTION_FILTER}",
                f"--metadata=repository-url:{repository}", capture=True,
            )
        except FileNotFoundError as error:
            raise ValueError("Description generation requires Pandoc 3.8.3+ on PATH.") from error
        if not contents:
            raise ValueError(f"Pandoc produced an empty description for {filename}.")
        descriptions.append((ROOT / filename, contents + "\n"))
    for destination, contents in descriptions:
        destination.write_text(contents, encoding="utf-8")


class GameApi(Enum):
    LEGACY14 = "Legacy14"
    LEGACY26 = "Legacy26"
    MODERN = "Modern"


@dataclass(frozen=True)
class GameInstallation:
    api: GameApi
    directory: Path

    @classmethod
    def parse(cls, api: str, directory: str, relative_to: Path) -> GameInstallation:
        game_api = GameApi(api)
        if not directory.strip():
            raise ValueError("Game directory must not be empty.")
        path = Path(directory).expanduser()
        if not path.is_absolute():
            path = relative_to / path
        path = path.resolve()
        if not path.is_dir():
            raise ValueError(f"Game directory does not exist: {path}")
        return cls(game_api, path)


def load_games(config: Path) -> list[GameInstallation]:
    config = config.expanduser().resolve()
    document: object = json.loads(config.read_text(encoding="utf-8"))
    if not isinstance(document, dict) or set(document) != {"games"}:
        raise ValueError(f"{config} must contain only a 'games' array.")
    entries: object = document["games"]
    if not isinstance(entries, list) or not entries:
        raise ValueError(f"{config}: 'games' must be a non-empty array.")
    games: list[GameInstallation] = []
    for index, entry in enumerate(entries):
        if not isinstance(entry, dict) or set(entry) != {"api", "directory"}:
            raise ValueError(f"{config}: games[{index}] must contain only 'api' and 'directory'.")
        api: object = entry["api"]
        directory: object = entry["directory"]
        if not isinstance(api, str) or not isinstance(directory, str):
            raise ValueError(f"{config}: games[{index}] 'api' and 'directory' must be strings.")
        try:
            games.append(GameInstallation.parse(api, directory, config.parent))
        except ValueError as error:
            raise ValueError(f"{config}: games[{index}]: {error}") from error
    return games


def run(*arguments: str, capture: bool = False) -> str:
    print("+ " + shlex.join(arguments), flush=True)
    result = subprocess.run(
        arguments,
        cwd=ROOT,
        check=True,
        text=True,
        stdout=subprocess.PIPE if capture else None,
    )
    return result.stdout.strip() if capture else ""


def property_value(name: str, project: Path, game: GameInstallation) -> str:
    value = run(
        "dotnet",
        "msbuild",
        str(project),
        f"-getProperty:{name}",
        f"-p:Configuration={CONFIGURATION}",
        f"-p:GameDir={game.directory}",
        capture=True,
    )
    if not value:
        raise ValueError(f"{project.name} has no {name} property.")
    return value


def build(project: Path, game: GameInstallation, *options: str) -> None:
    run(
        "dotnet",
        "build",
        str(project),
        "-c",
        CONFIGURATION,
        f"-p:GameDir={game.directory}",
        *options,
    )


def verify_package(package: Path, version: str, assembly: bytes, assembly_name: str) -> None:
    with ZipFile(package) as archive:
        root = Path(assembly_name).stem
        metadata = ElementTree.fromstring(archive.read(f"{root}/ModInfo.xml"))
        packaged_version = metadata.find("Version")
        if packaged_version is None or packaged_version.get("value") != version:
            raise ValueError("Packaged ModInfo.xml does not match the project version.")
        if archive.read(f"{root}/{assembly_name}") != assembly:
            raise ValueError("Packaged DLL differs from the DLL that passed the checks.")


def prepare(games: list[GameInstallation], version: str) -> Path:
    generate_descriptions()
    build(PROJECT, games[0])
    assembly_path = Path(property_value("TargetPath", PROJECT, games[0]))
    assembly = assembly_path.read_bytes()
    for game in games:
        build(TEST_PROJECT, game, f"-p:GameApi={game.api.value}", f"-p:ProductionAssembly={assembly_path}")
        test_path = Path(property_value("TargetPath", TEST_PROJECT, game))
        if test_path.with_name(assembly_path.name).read_bytes() != assembly:
            raise ValueError("The test harness must use the unchanged production DLL.")
        harmony = property_value("HarmonyDir", PROJECT, game)
        run("dotnet", str(test_path), str(game.directory), harmony)

    build(PROJECT, games[0], "-t:PackageModlet")
    package = Path(property_value("PackagePath", PROJECT, games[0]))
    verify_package(package, version, assembly, assembly_path.name)
    return package


def require_clean_tree(expected_commit: str | None = None) -> str:
    if run("git", "status", "--porcelain=v1", "--untracked-files=all", capture=True):
        raise ValueError("Commit or stash all changes before publishing; use --prepare-only to check uncommitted work.")
    commit = run("git", "rev-parse", "HEAD", capture=True)
    if expected_commit is not None and commit != expected_commit:
        raise ValueError("HEAD changed while preparing the release.")
    return commit


def matching_tag_exists(tag: str, commit: str, remote: str | None = None) -> bool:
    reference = f"refs/tags/{tag}"
    if remote is None:
        if not run("git", "tag", "--list", tag, capture=True):
            return False
        tagged_commit = run("git", "rev-parse", f"{reference}^{{commit}}", capture=True)
    else:
        output = run("git", "ls-remote", "--tags", remote, reference, reference + "^{}", capture=True)
        if not output:
            return False
        references = [line.split() for line in output.splitlines()]
        tagged_commit = next((sha for sha, ref in references if ref == reference + "^{}"), references[0][0])
    if tagged_commit != commit:
        raise ValueError(f"{tag} already points to a different commit{' on origin' if remote else ''}.")
    return True


def release(games: list[GameInstallation], prepare_only: bool) -> None:
    version = property_value("Version", PROJECT, games[0])
    if re.fullmatch(r"(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)", version) is None:
        raise ValueError(f"Expected a stable major.minor.patch version, got {version!r}.")
    if prepare_only:
        print(f"Prepared {prepare(games, version)}", flush=True)
        return

    commit = require_clean_tree()
    remote = run("git", "remote", "get-url", "--push", "origin", capture=True)
    repository = run("gh", "repo", "view", remote, "--json", "nameWithOwner", "--jq", ".nameWithOwner", capture=True)
    tag = f"v{version}"
    package = prepare(games, version)
    require_clean_tree(commit)
    local_tag = matching_tag_exists(tag, commit)
    remote_tag = matching_tag_exists(tag, commit, remote)
    if not local_tag and not remote_tag:
        run("git", "tag", "-a", tag, commit, "-m", f"SlotGuard {version}")
    if not remote_tag:
        run("git", "push", remote, f"refs/tags/{tag}:refs/tags/{tag}")
    run(
        "gh",
        "release",
        "create",
        tag,
        str(package),
        "--repo",
        repository,
        "--verify-tag",
        "--generate-notes",
        "--title",
        f"SlotGuard {version}",
    )


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    source = parser.add_mutually_exclusive_group()
    source.add_argument(
        "--config",
        type=Path,
        default=DEFAULT_CONFIG,
        help="Game installation JSON file (default: release.json beside this script).",
    )
    source.add_argument(
        "--game",
        action="append",
        nargs=2,
        metavar=("API", "DIRECTORY"),
        help="Repeat for each test installation. API: "
        + ", ".join(api.value for api in GameApi)
        + ". Replaces the config's game list; production builds against the first installation.",
    )
    parser.add_argument(
        "--prepare-only",
        action="store_true",
        help="Build, test and package without GitHub access or tag changes; allows uncommitted work.",
    )
    arguments = parser.parse_args()
    try:
        games = (
            [GameInstallation.parse(api, directory, Path.cwd()) for api, directory in arguments.game]
            if arguments.game
            else load_games(arguments.config)
        )
        release(games, arguments.prepare_only)
    except (OSError, ValueError, KeyError, ElementTree.ParseError, subprocess.CalledProcessError) as error:
        print(f"Release failed: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
