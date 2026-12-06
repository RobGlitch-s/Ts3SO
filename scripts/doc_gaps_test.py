"""Offline contracts for doc_gaps.py, on a throwaway git repository."""

import contextlib
import io
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

from scripts import doc_gaps

CLI = "import argparse\nparser = argparse.ArgumentParser()\nparser.add_argument('--old')\n"
DAY = 86400


class Repo:
    def __init__(self, root: Path):
        self.root = root
        self.clock = 1_700_000_000
        self.git("init", "-q", "-b", "main")

    def git(self, *args: str) -> None:
        stamp = f"{self.clock} +0000"
        env = {**os.environ, "GIT_AUTHOR_DATE": stamp, "GIT_COMMITTER_DATE": stamp, "GIT_AUTHOR_NAME": "t",
               "GIT_AUTHOR_EMAIL": "t@example.invalid", "GIT_COMMITTER_NAME": "t",
               "GIT_COMMITTER_EMAIL": "t@example.invalid"}
        subprocess.run(["git", "-C", str(self.root), "-c", "commit.gpgsign=false", *args], check=True, env=env,
                       capture_output=True)

    def commit(self, files: dict[str, str], days_later: int = 0) -> None:
        self.clock += days_later * DAY
        for rel, text in files.items():
            path = self.root / rel
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(text, encoding="utf-8")
        self.git("add", "-A")
        self.git("commit", "-q", "-m", "change")


class DocGapsTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.repo = Repo(Path(temp.name))
        self.repo.commit({
            "docs/tools.md": "Use `scripts/known.py` and `tools/kit/`.\n\n"
                             "`git ls-files scripts` reports 9 tracked files here.\n",
            "scripts/known.py": CLI,
            "scripts/hidden.py": CLI,
            "scripts/library.py": "def helper():\n    return 1\n",
            "scripts/known_test.py": CLI,
            "scripts/_private.py": CLI,
            "tools/kit/run.py": "x = 1\n",
            "tools/lost/run.py": "x = 1\n",
            "tools/lost/tests/test_run.py": "x = 1\n",
        })

    def test_only_command_line_scripts_and_tool_packages_without_a_page_are_listed(self):
        report = doc_gaps.collect(self.repo.root)
        self.assertEqual(report["undocumented"], ["scripts/hidden.py", "tools/lost"])
        self.assertEqual(report["units"], 4)

    def test_a_mirror_private_tool_is_documented_by_a_private_page_only(self):
        self.repo.commit({".github/public-mirror-manifest.json": json.dumps({"deny_files": ["scripts/hidden.py"]}),
                          "AGENTS.md": "Run `scripts/hidden.py` and `tools/lost/`.\n"})
        self.assertEqual(doc_gaps.collect(self.repo.root)["undocumented"], ["tools/lost"])

    def test_a_package_readme_or_its_path_in_a_page_documents_it(self):
        self.repo.commit({"README.md": "See hidden.py and the lost tools."})
        self.assertEqual(doc_gaps.collect(self.repo.root)["undocumented"], ["tools/lost"])
        self.repo.commit({"tools/lost/README.md": "What these do."})
        self.assertEqual(doc_gaps.collect(self.repo.root)["undocumented"], [])

    def test_page_is_stale_only_when_a_named_source_moved_well_after_it(self):
        self.repo.commit({"scripts/known.py": CLI + "# small\n"}, days_later=3)
        self.assertEqual(doc_gaps.collect(self.repo.root)["stale"], [])
        self.repo.commit({"scripts/known.py": CLI + "# later\n"}, days_later=20)
        self.assertEqual(doc_gaps.collect(self.repo.root)["stale"],
                         [{"page": "docs/tools.md", "source": "scripts/known.py", "days_behind": 23}])
        self.repo.commit({"docs/tools.md": "Use `scripts/known.py`, `tools/kit/`. 5 files.\n"}, days_later=1)
        self.assertEqual(doc_gaps.collect(self.repo.root)["stale"], [])

    def test_a_count_that_differs_from_git_is_reported(self):
        self.assertEqual(doc_gaps.collect(self.repo.root)["count_drift"],
                         [{"page": "docs/tools.md", "path": "scripts", "says": 9, "actual": 5}])

    def test_branch_reports_a_new_tool_and_a_new_flag_and_fail_new_exits_1(self):
        self.repo.git("branch", "base")
        self.repo.commit({
            "scripts/fresh.py": CLI,
            "scripts/known.py": CLI + "parser.add_argument('--added')\n",
            "scripts/hidden.py": CLI + "parser.add_argument('--unseen')\n",
        })
        branch = doc_gaps.collect(self.repo.root, "base")["branch"]
        self.assertEqual(branch["new_undocumented"], ["scripts/fresh.py"])
        # hidden.py has no page at all: it is in the backlog list, not in the flag list.
        self.assertEqual(branch["new_flags_undocumented"], [{"script": "scripts/known.py", "flag": "--added"}])
        self.assertEqual(branch["docs_changed"], [])
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            self.assertEqual(doc_gaps.main(["--root", str(self.repo.root), "--base", "base", "--fail-new"]), 1)
            self.assertEqual(doc_gaps.main(["--root", str(self.repo.root), "--base", "base"]), 0)
        self.assertIn("scripts/fresh.py", out.getvalue())
        self.repo.commit({"docs/tools.md": "`scripts/known.py --added`, `scripts/fresh.py`, `tools/kit/`.\n"})
        branch = doc_gaps.collect(self.repo.root, "base")["branch"]
        self.assertEqual((branch["new_undocumented"], branch["new_flags_undocumented"]), ([], []))
        self.assertEqual(branch["docs_changed"], ["docs/tools.md"])

    def test_a_missing_base_skips_the_branch_check_and_json_summary_is_valid(self):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = doc_gaps.main(["--root", str(self.repo.root), "--base", "origin/nowhere", "--fail-new", "--json",
                                  "--summary", "--limit", "1"])
        report = json.loads(out.getvalue())
        self.assertEqual(code, 0)
        self.assertIn("skipped", report["branch"])
        self.assertEqual(report["undocumented"], ["scripts/hidden.py"])
        self.assertEqual(report["totals"]["undocumented"], 2)


if __name__ == "__main__":
    unittest.main()
