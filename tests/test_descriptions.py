from __future__ import annotations

from contextlib import ExitStack, redirect_stdout
import io
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

from scripts import release


class DescriptionTests(unittest.TestCase):
    def setUp(self) -> None:
        context = ExitStack()
        self.addCleanup(context.close)
        self.root = Path(context.enter_context(TemporaryDirectory()))
        self.source = self.root / "README_PLAYER.md"
        self.nexus = self.root / "desc.nexus.txt"
        self.seven_days = self.root / "desc.7dtd.txt"
        self.repository = "https://github.com/author/mod"
        original_run = release.run

        def run(*arguments: str, capture: bool = False) -> str:
            if arguments == ("git", "remote", "get-url", "origin"):
                return self.repository + ".git"
            return original_run(*arguments, capture=capture)

        context.enter_context(patch.object(release, "ROOT", self.root))
        context.enter_context(patch.object(release, "run", side_effect=run))
        context.enter_context(redirect_stdout(io.StringIO()))

    def test_renders_player_content_and_preserves_tables_lists_code_and_unicode(self) -> None:
        (self.root / "README.md").write_text("Developer-only content", encoding="utf-8")
        self.source.write_text(
            '# Mod\n\nUse **bold**, *italic*, `Settings.xml` and →.\n\n'
            '- Outer\n  - Inner\n\n1. Exit.\n2. Install.\n\n'
            '```xml\n<Mod enabled="true" />\n```\n\n'
            '| Setting | Meaning |\n| --- | --- |\n| `Both` | **Everything** |\n',
            encoding="utf-8",
        )
        release.generate_descriptions()
        nexus = self.nexus.read_text(encoding="utf-8")
        markdown = self.seven_days.read_text(encoding="utf-8")
        for value in ("[b]bold[/b]", "[i]italic[/i]", "[*]Outer", "[*]Inner", "[list=1]", "→"):
            self.assertIn(value, nexus)
        self.assertIn('[code]<Mod enabled="true" />\n[/code]', nexus)
        self.assertIn("[b]Setting[/b]: Meaning", nexus)
        self.assertIn("[*][b]Both[/b]: [b]Everything[/b]", nexus)
        self.assertNotIn("[table]", nexus)
        self.assertIn("**bold**", markdown)
        self.assertIn("`Settings.xml`", markdown)
        self.assertIn("| Setting", markdown)
        self.assertIn('<Mod enabled="true" />', markdown)
        for contents in (nexus, markdown):
            self.assertNotIn("Developer-only", contents)
            self.assertTrue(contents.endswith("\n"))

    def test_resolves_relative_and_reference_links_images_and_anchors(self) -> None:
        self.source.write_text(
            '[Guide][guide] [License](./LICENSE) [Settings](#settings)\n\n'
            '[Site](https://example.org/page) [Mail](mailto:author@example.org)\n\n'
            '![Preview](images/../preview.png)\n\n'
            '[guide]: docs/guide.md#controls\n',
            encoding="utf-8",
        )
        release.generate_descriptions()
        for path in (self.nexus, self.seven_days):
            with self.subTest(path=path.name):
                contents = path.read_text(encoding="utf-8")
                for target in (
                    f"{self.repository}/blob/HEAD/docs/guide.md#controls",
                    f"{self.repository}/blob/HEAD/LICENSE",
                    f"{self.repository}/blob/HEAD/README_PLAYER.md#settings",
                    f"{self.repository}/raw/HEAD/preview.png",
                    "https://example.org/page", "author@example.org",
                ):
                    self.assertIn(target, contents)
        self.assertIn(f"[img]{self.repository}/raw/HEAD/preview.png[/img]", self.nexus.read_text(encoding="utf-8"))

    def test_regenerates_outputs_after_player_guide_changes(self) -> None:
        for content in ("# Old guide", "# New guide"):
            self.source.write_text(content, encoding="utf-8")
            release.generate_descriptions()
        for path in (self.nexus, self.seven_days):
            contents = path.read_text(encoding="utf-8")
            self.assertIn("New guide", contents)
            self.assertNotIn("Old guide", contents)

    def test_missing_or_empty_guide_fails_without_replacing_outputs(self) -> None:
        with self.assertRaises(FileNotFoundError):
            release.generate_descriptions()
        self.source.write_text(" \n", encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "player guide is empty"):
            release.generate_descriptions()
        self.assertFalse(self.nexus.exists())
        self.assertFalse(self.seven_days.exists())

    def test_missing_pandoc_has_an_actionable_error(self) -> None:
        self.source.write_text("# Mod", encoding="utf-8")
        with (
            patch.object(release, "run", side_effect=[self.repository, FileNotFoundError("pandoc")]),
            self.assertRaisesRegex(ValueError, "Pandoc 3.8.3"),
        ):
            release.generate_descriptions()

    def test_failed_second_conversion_preserves_both_previous_outputs(self) -> None:
        self.source.write_text("# Mod", encoding="utf-8")
        for path in (self.nexus, self.seven_days):
            path.write_text("Previous description\n", encoding="utf-8")
        with (
            patch.object(release, "run", side_effect=[
                self.repository, "New Nexus description", subprocess.CalledProcessError(1, ["pandoc"]),
            ]),
            self.assertRaises(subprocess.CalledProcessError),
        ):
            release.generate_descriptions()
        for path in (self.nexus, self.seven_days):
            self.assertEqual(path.read_text(encoding="utf-8"), "Previous description\n")

    def test_accepts_https_and_ssh_github_origins(self) -> None:
        for remote in (
            self.repository, self.repository + ".git", self.repository + ".git/",
            "git@github.com:author/mod.git", "ssh://git@github.com/author/mod.git",
        ):
            with self.subTest(remote=remote):
                self.assertEqual(release.github_repository_url(remote), self.repository)
        for remote in ("", "/local/repository", "https://example.org/author/mod.git"):
            with self.subTest(remote=remote), self.assertRaisesRegex(ValueError, "GitHub origin URL"):
                release.github_repository_url(remote)


if __name__ == "__main__":
    unittest.main()
