"""Tests for the MkDocs hook that gives each documentation page its own meta description."""

from __future__ import annotations

import importlib.util
import unittest
from pathlib import Path
from types import SimpleNamespace

_HOOK = Path(__file__).resolve().parent.parent / "overrides" / "hooks" / "seo_meta.py"
_spec = importlib.util.spec_from_file_location("seo_meta", _HOOK)
assert _spec is not None and _spec.loader is not None
seo_meta = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(seo_meta)


class DescribeTests(unittest.TestCase):
    def test_takes_first_prose_paragraph_and_strips_markup(self) -> None:
        markdown = (
            "﻿# Network protocol\n\n"
            '!!! note "Heads up"\n    Indented admonition text is skipped.\n\n'
            "| a | b |\n|---|---|\n\n"
            "```\ncode is skipped\n```\n\n"
            "This page describes the **JSON** protocol used by the\n"
            "[dedicated server](server-cli.md) and `clients`{ .x }.\n\n"
            "A later paragraph.\n"
        )
        self.assertEqual(
            seo_meta.describe(markdown),
            "This page describes the JSON protocol used by the dedicated server and clients.",
        )

    def test_joins_short_paragraphs_until_long_enough(self) -> None:
        self.assertEqual(
            seo_meta.describe("# T\n\nShort one.\n\nA second paragraph that makes the text long enough.\n"),
            "Short one. A second paragraph that makes the text long enough.",
        )

    def test_long_text_is_cut_to_the_limit(self) -> None:
        sentence = "The host runs shared gameplay and clients show the result of each decision. "
        result = seo_meta.describe("# T\n\n" + sentence * 5)
        assert result is not None
        self.assertLessEqual(len(result), seo_meta.MAX_LENGTH)
        self.assertTrue(result.endswith("."))
        words = "word " * 80
        cut = seo_meta.describe("# T\n\n" + words)
        assert cut is not None
        self.assertLessEqual(len(cut), seo_meta.MAX_LENGTH)
        self.assertTrue(cut.endswith("…"))

    def test_page_without_prose_has_no_description(self) -> None:
        self.assertIsNone(seo_meta.describe("# Title\n\n- [a](a.md)\n- [b](b.md)\n"))


class HookTests(unittest.TestCase):
    def test_front_matter_description_wins(self) -> None:
        page = SimpleNamespace(meta={"description": "Written by hand."})
        seo_meta.on_page_markdown("# T\n\n" + "Some long enough prose paragraph here. " * 3, page, None, None)
        self.assertEqual(page.meta["description"], "Written by hand.")

    def test_fills_missing_description(self) -> None:
        page = SimpleNamespace(meta={})
        seo_meta.on_page_markdown("# T\n\nA paragraph of prose that is comfortably long enough to use.\n", page, None, None)
        self.assertEqual(page.meta["description"], "A paragraph of prose that is comfortably long enough to use.")


if __name__ == "__main__":
    unittest.main()
