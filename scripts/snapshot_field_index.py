"""Offline index of snapshot fields and lexical member references.

    python scripts/snapshot_field_index.py
    python scripts/snapshot_field_index.py --field SimSnapshot.PostureType
    python scripts/snapshot_field_index.py --json

The declaration is wire-schema evidence, not proof that a field reaches a game.
References are exact-case `.Field` text matches, not typed C# symbol resolution:
unrelated types, comments and strings can match; aliases, positional constructors,
serialization and other event streams can be missed. No match is a research lead,
not proof that state is local, unscoped, unsupported or unsynchronized. Inspect
the linked source and runtime evidence before making an authority claim.

This tool reads source locations only; it does not connect to a stack or
write files. It intentionally excludes tests, generated output and the Rust path.
"""
from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SCHEMA = Path("SimsOnline.Protocol") / "SimulationSnapshot.cs"
RECORDS = ("SimulationSnapshot", "SimSnapshot", "ObjectSnapshot")
SCOPES = (
    ("server", Path("DedicatedServer"), ("Mirroring",)),
    ("mirror", Path("DedicatedServer") / "Mirroring", ()),
    ("client", Path("SimsOnline.Client"), ()),
    ("host-mod", Path("SimsOnlineServerHostMod"), ()),
)
SKIP_DIRS = {"bin", "obj"}


def declarations(text: str) -> list[dict]:
    """Parse the three positional snapshot records; fail if their format changes."""
    result = []
    for record in RECORDS:
        match = re.search(r"\bpublic\s+sealed\s+record\s+" + record + r"\s*\((.*?)\)\s*;", text, re.S)
        if not match:
            raise ValueError(f"cannot find positional record {record}")
        body = re.sub(r"(?m)^\s*///.*$", "", match.group(1))
        for item in body.split(","):
            field = re.fullmatch(r"\s*([\w.<>?\[\]]+)\s+(\w+)(?:\s*=\s*[^,]+)?\s*", item)
            if not field:
                raise ValueError(f"unsupported declaration in {record}: {item.strip()!r}")
            result.append({"record": record, "field": field.group(2), "type": field.group(1)})
    return result


def build_index(root: Path) -> list[dict]:
    fields = declarations((root / SCHEMA).read_text(encoding="utf-8-sig"))
    names = {field["field"] for field in fields}
    references: dict[str, dict[str, list[dict]]] = {
        name: {scope: [] for scope, _, _ in SCOPES} for name in names
    }
    member = re.compile(r"\.\s*([A-Za-z_]\w*)\b")
    for scope, directory, excluded in SCOPES:
        base = root / directory
        if not base.is_dir():
            raise ValueError(f"missing source directory: {directory}")
        for path in sorted(base.rglob("*.cs")):
            relative = path.relative_to(base)
            if any(part in SKIP_DIRS or part in excluded for part in relative.parts[:-1]):
                continue
            for number, line in enumerate(path.read_text(encoding="utf-8-sig").splitlines(), 1):
                matched = set(member.findall(line)) & names
                for name in sorted(matched):
                    references[name][scope].append({
                        "path": str(path.relative_to(root)),
                        "line": number,
                        "text": line.strip(),
                    })
    for field in fields:
        field["references"] = references[field["field"]]
    return fields


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--field", help="show references for Record.Field")
    parser.add_argument("--json", action="store_true", help="emit full source references as JSON")
    args = parser.parse_args(argv)
    try:
        fields = build_index(ROOT)
    except (OSError, UnicodeError, ValueError) as exc:
        print(f"snapshot field index: {exc}", file=sys.stderr)
        return 2
    if args.field:
        fields = [field for field in fields if f'{field["record"]}.{field["field"]}' == args.field]
        if not fields:
            print(f"snapshot field index: unknown field {args.field}", file=sys.stderr)
            return 2
    if args.json:
        print(json.dumps({
            "schema": str(SCHEMA),
            "caveat": "Lexical references only; not typed, not proof of authority, replication or coverage.",
            "fields": fields,
        }, indent=2))
        return 0
    print("Snapshot schema fields; lexical .Field references (not typed, not replication or authority proof).")
    print("No match is not proof of a gap. Same-named fields share references; other streams are excluded.")
    for field in fields:
        counts = " ".join(f"{scope}={len(refs)}" for scope, refs in field["references"].items())
        print(f'{field["record"]}.{field["field"]} ({field["type"]})  {counts}')
        if args.field:
            for scope, refs in field["references"].items():
                for ref in refs:
                    print(f'  {scope} {ref["path"]}:{ref["line"]}: {ref["text"]}')
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
