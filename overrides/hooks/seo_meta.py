"""MkDocs hook: give every page its own meta description.

Without this, every page publishes the same ``site_description`` and search
results show one snippet for the whole site. A page can still set
``description:`` in its front matter; this hook only fills the gap by taking
the first prose paragraph under the page title.

This file lives under ``overrides/`` so it travels with the theme overrides to
wherever the docs are built. MkDocs does not copy ``*.py`` files from a theme
directory into the built site.
"""

from __future__ import annotations

import re
from typing import Any

MAX_LENGTH = 160
MIN_LENGTH = 50

_SKIP_PREFIXES = ("#", "<", "|", "!!!", "???", "===", "![", "---", "[^", ">")
_FENCE = re.compile(r"^\s*(```|~~~)")
_LIST_ITEM = re.compile(r"^\s*(?:[-*+]|\d+\.)\s+")
_INLINE = (
    (re.compile(r"!\[[^\]]*\]\([^)]*\)"), ""),  # images
    (re.compile(r"\[([^\]]+)\]\([^)]*\)"), r"\1"),  # inline links
    (re.compile(r"\[([^\]]+)\]\[[^\]]*\]"), r"\1"),  # reference links
    (re.compile(r"\{\s*[:.#][^}]*\}"), ""),  # attribute lists
    (re.compile(r"<[^>]+>"), ""),  # inline HTML
    (re.compile(r"[*_`]+"), ""),  # emphasis and code marks
    (re.compile(r"\s+"), " "),
)


def _plain(text: str) -> str:
    for pattern, replacement in _INLINE:
        text = pattern.sub(replacement, text)
    return text.strip()


def _paragraphs(markdown: str):
    """Yield prose paragraphs, skipping headings, code, tables, lists and admonitions."""
    in_fence = False
    block: list[str] = []
    for raw in markdown.lstrip("﻿").splitlines():
        if _FENCE.match(raw):
            in_fence = not in_fence
            if block:
                yield " ".join(block)
                block = []
            continue
        if in_fence:
            continue
        line = raw.strip()
        indented = raw.startswith(("    ", "\t"))
        if not line or indented or line.startswith(_SKIP_PREFIXES) or _LIST_ITEM.match(raw):
            if block:
                yield " ".join(block)
                block = []
            continue
        block.append(line)
    if block:
        yield " ".join(block)


def _shorten(text: str) -> str:
    if len(text) <= MAX_LENGTH:
        return text
    cut = text[:MAX_LENGTH]
    sentence_end = max(cut.rfind(". "), cut.rfind("? "), cut.rfind("! "))
    if sentence_end >= MIN_LENGTH * 2:
        return cut[: sentence_end + 1]
    return cut[: cut.rfind(" ")].rstrip(",;:-") + "…"


def describe(markdown: str) -> str | None:
    """Return a description of at most MAX_LENGTH characters, or None when the page has no prose."""
    collected = ""
    for paragraph in _paragraphs(markdown):
        collected = f"{collected} {_plain(paragraph)}".strip()
        if len(collected) >= MIN_LENGTH:
            break
    return _shorten(collected) if len(collected) >= MIN_LENGTH else None


def on_page_markdown(markdown: str, page: Any, config: Any, files: Any) -> str:  # noqa: ARG001
    if not page.meta.get("description"):
        description = describe(markdown)
        if description:
            page.meta["description"] = description
    return markdown
