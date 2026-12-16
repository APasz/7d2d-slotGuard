from __future__ import annotations

from contextlib import ExitStack
import io
import json
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
from zipfile import ZipFile

from scripts import release


class GameConfigTests(unittest.TestCase):
    def setUp(self) -> None:
        temporary = TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.directory = Path(temporary.name)
        self.config = self.directory / "release.json"
        self.game_directory = self.directory / "game with spaces"
        self.game_directory.mkdir()

    def write_config(self, document: object) -> None:
        self.config.write_text(json.dumps(document), encoding="utf-8")

    def test_loads_ordered_installations_and_resolves_paths_beside_config(self) -> None:
        self.write_config({"games": [
            {"api": "Legacy26", "directory": self.game_directory.name},
            {"api": "Legacy26", "directory": str(self.game_directory)},
            {"api": "Modern", "directory": "."},
        ]})
        self.assertEqual(release.load_games(self.config), [
            release.GameInstallation(release.GameApi.LEGACY26, self.game_directory),
            release.GameInstallation(release.GameApi.LEGACY26, self.game_directory),
            release.GameInstallation(release.GameApi.MODERN, self.directory),
        ])

    def test_rejects_invalid_structure_fields_values_and_paths(self) -> None:
        invalid_documents: tuple[object, ...] = (
            [], {}, {"games": []}, {"games": {}}, {"games": [], "extra": True},
            {"games": [None]},
            {"games": [{"api": "Modern"}]},
            {"games": [{"api": "Modern", "directory": ".", "extra": True}]},
            {"games": [{"api": True, "directory": "."}]},
            {"games": [{"api": "Modern", "directory": 42}]},
            {"games": [{"api": "Unknown", "directory": "."}]},
            {"games": [{"api": "Modern", "directory": ""}]},
            {"games": [{"api": "Modern", "directory": "missing"}]},
        )
        for document in invalid_documents:
            with self.subTest(document=document):
                self.write_config(document)
                with self.assertRaises(ValueError):
                    release.load_games(self.config)

    def test_reports_missing_or_malformed_config_without_releasing(self) -> None:
        for contents in (None, "{invalid JSON"):
            with self.subTest(contents=contents):
                if contents is not None:
                    self.config.write_text(contents, encoding="utf-8")
                with (
                    patch.object(release, "DEFAULT_CONFIG", self.config),
                    patch("sys.argv", ["release.py", "--prepare-only"]),
                    patch("sys.stderr", new_callable=io.StringIO) as errors,
                    patch.object(release, "release") as publish,
                ):
                    self.assertEqual(release.main(), 1)
                    self.assertIn("Release failed:", errors.getvalue())
                    publish.assert_not_called()

    def test_main_uses_default_or_explicit_config(self) -> None:
        self.write_config({"games": [{"api": "Modern", "directory": "."}]})
        for options in ([], ["--config", str(self.config)]):
            with self.subTest(options=options):
                with (
                    patch.object(release, "DEFAULT_CONFIG", self.config),
                    patch("sys.argv", ["release.py", "--prepare-only", *options]),
                    patch.object(release, "release") as publish,
                ):
                    self.assertEqual(release.main(), 0)
                    publish.assert_called_once_with(
                        [release.GameInstallation(release.GameApi.MODERN, self.directory)], True,
                    )

    def test_cli_games_override_missing_config(self) -> None:
        with (
            patch.object(release, "DEFAULT_CONFIG", self.config),
            patch("sys.argv", ["release.py", "--prepare-only", "--game", "Legacy14", str(self.game_directory)]),
            patch.object(release, "release") as publish,
        ):
            self.assertEqual(release.main(), 0)
            publish.assert_called_once_with(
                [release.GameInstallation(release.GameApi.LEGACY14, self.game_directory)], True,
            )


class PackageTests(unittest.TestCase):
    def test_rejects_mismatched_metadata_or_untested_dll(self) -> None:
        with TemporaryDirectory() as directory:
            package = Path(directory) / "SlotGuard.zip"
            for version, assembly, valid in (
                ("1.0.0", b"tested DLL", True),
                ("0.0.0", b"tested DLL", False),
                ("1.0.0", b"different DLL", False),
            ):
                with self.subTest(version=version, assembly=assembly):
                    with ZipFile(package, "w") as archive:
                        archive.writestr("SlotGuard/ModInfo.xml", f'<xml><Version value="{version}" /></xml>')
                        archive.writestr("SlotGuard/SlotGuard.dll", assembly)
                    if valid:
                        release.verify_package(package, "1.0.0", b"tested DLL", "SlotGuard.dll")
                    else:
                        with self.assertRaises(ValueError):
                            release.verify_package(package, "1.0.0", b"tested DLL", "SlotGuard.dll")


class PrepareTests(unittest.TestCase):
    def test_description_failure_prevents_building(self) -> None:
        games = [release.GameInstallation(release.GameApi.MODERN, Path("/game"))]
        with (
            patch.object(release, "generate_descriptions", side_effect=ValueError("Invalid description")),
            patch.object(release, "build") as build,
            self.assertRaisesRegex(ValueError, "Invalid description"),
        ):
            release.prepare(games, "1.0.0")
        build.assert_not_called()


class TagTests(unittest.TestCase):
    def test_remote_annotated_tag_uses_peeled_commit(self) -> None:
        with patch.object(release, "run", return_value="tag-object\trefs/tags/v1.0.0\ncommit\trefs/tags/v1.0.0^{}"):
            self.assertTrue(release.matching_tag_exists("v1.0.0", "commit", "origin"))

    def test_lightweight_tag_and_missing_tag(self) -> None:
        for output, exists in (("commit\trefs/tags/v1.0.0", True), ("", False)):
            with self.subTest(output=output), patch.object(release, "run", return_value=output):
                self.assertEqual(release.matching_tag_exists("v1.0.0", "commit", "origin"), exists)

    def test_rejects_conflicting_local_and_remote_tags(self) -> None:
        for remote, outputs in ((None, ["v1.0.0", "other"]), ("origin", ["other\trefs/tags/v1.0.0"])):
            with self.subTest(remote=remote), patch.object(release, "run", side_effect=outputs):
                with self.assertRaisesRegex(ValueError, "different commit"):
                    release.matching_tag_exists("v1.0.0", "commit", remote)


class ReleaseTests(unittest.TestCase):
    def setUp(self) -> None:
        context = ExitStack()
        self.addCleanup(context.close)
        self.games = [release.GameInstallation(release.GameApi.MODERN, Path("/game"))]
        self.package = Path("/dist/SlotGuard-1.0.0.zip")
        self.run = context.enter_context(patch.object(release, "run", return_value="owner/repo"))
        context.enter_context(patch.object(release, "property_value", return_value="1.0.0"))
        self.prepare = context.enter_context(patch.object(release, "prepare", return_value=self.package))
        self.clean = context.enter_context(patch.object(release, "require_clean_tree", return_value="commit"))
        self.tags = context.enter_context(patch.object(release, "matching_tag_exists", return_value=False))

    def mutations(self) -> list[tuple[str, ...]]:
        return [
            call.args for call in self.run.call_args_list
            if call.args[:2] in (("git", "tag"), ("git", "push"), ("gh", "release"))
        ]

    def test_prepare_only_has_no_git_or_github_access(self) -> None:
        release.release(self.games, prepare_only=True)
        self.prepare.assert_called_once_with(self.games, "1.0.0")
        self.run.assert_not_called()
        self.clean.assert_not_called()

    def test_failed_checks_do_not_tag_or_publish(self) -> None:
        self.prepare.side_effect = subprocess.CalledProcessError(1, ["dotnet", "checks.exe"])
        with self.assertRaises(subprocess.CalledProcessError):
            release.release(self.games, prepare_only=False)
        self.assertEqual(self.mutations(), [])

    def test_working_tree_change_during_build_does_not_publish(self) -> None:
        self.clean.side_effect = ["commit", ValueError("HEAD changed")]
        with self.assertRaisesRegex(ValueError, "HEAD changed"):
            release.release(self.games, prepare_only=False)
        self.assertEqual(self.mutations(), [])

    def test_creates_matching_tag_and_uploads_only_the_verified_archive(self) -> None:
        release.release(self.games, prepare_only=False)
        mutations = self.mutations()
        self.assertEqual(mutations[0], ("git", "tag", "-a", "v1.0.0", "commit", "-m", "SlotGuard 1.0.0"))
        self.assertEqual(mutations[1][:2], ("git", "push"))
        self.assertEqual(mutations[2], (
            "gh", "release", "create", "v1.0.0", str(self.package), "--repo", "owner/repo",
            "--verify-tag", "--generate-notes", "--title", "SlotGuard 1.0.0",
        ))

    def test_remote_tag_from_failed_upload_can_be_reused(self) -> None:
        self.tags.side_effect = [False, True]
        release.release(self.games, prepare_only=False)
        self.assertEqual([call[:3] for call in self.mutations()], [("gh", "release", "create")])


if __name__ == "__main__":
    unittest.main()
