"""Run the stable release workflow step against an offline GitHub CLI fixture."""

import json
from pathlib import Path
import subprocess
import tempfile
import textwrap
import unittest


class ReleaseDraftTests(unittest.TestCase):
    tag = "v1.4.0"
    draft = {"tag_name": tag, "draft": True, "prerelease": False}

    def run_step(self, pages, *, lookup_status=0):
        workflow = Path(__file__).resolve().parents[1] / ".github/workflows/release.yml"
        step = workflow.read_text().split("      - name: Create or update GitHub Release Draft\n", 1)[1]
        script = textwrap.dedent(step.split("        run: |\n", 1)[1].split("\n      - ", 1)[0])
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "release-assets").mkdir()
            (root / "release-assets/SHA256SUMS.txt").touch()
            (root / "pages.json").write_text(json.dumps(pages))
            fixture = """
                gh() {
                    case "$1 $2" in
                        'api --paginate')
                            [[ "$3" == --slurp && "$4" == "repos/$GH_REPO/releases?per_page=100" ]] || exit 99
                            cat pages.json; return "$LOOKUP_STATUS" ;;
                        'release view') return 0 ;;
                        'release '*) echo "$*" >> writes ;;
                        *) exit 99 ;;
                    esac
                }
            """
            result = subprocess.run(
                ["bash", "-eo", "pipefail", "-c", fixture + script], cwd=tmp,
                env={"TAG": self.tag, "GH_REPO": "owner/repo", "LOOKUP_STATUS": str(lookup_status)},
                text=True, capture_output=True)
            writes = root / "writes"
            return result.returncode, writes.read_text().splitlines() if writes.exists() else []

    def test_published_or_ambiguous_tag_is_never_modified(self):
        published = self.draft | {"draft": False}
        for pages in ([[{"tag_name": "v1.4.1"}], [published]], [[self.draft], [published]],
                      [[self.draft | {"prerelease": True}]], [[{"tag_name": self.tag}]]):
            with self.subTest(pages=pages):
                status, writes = self.run_step(pages)
                self.assertEqual(writes, [])
                self.assertNotEqual(status, 0)

    def test_lookup_failure_cannot_create_a_new_draft(self):
        for pages, lookup_status in (([[]], 1), ([], 0), ([{"message": "lookup failed"}], 0)):
            with self.subTest(pages=pages):
                status, writes = self.run_step(pages, lookup_status=lookup_status)
                self.assertNotEqual(status, 0)
                self.assertEqual(writes, [])

    def test_new_and_existing_drafts(self):
        status, writes = self.run_step([[{"tag_name": "v1.3.1"}]])
        self.assertEqual(status, 0)
        self.assertEqual(len(writes), 1)
        self.assertIn(f"release create {self.tag} ", writes[0])
        self.assertIn("--draft", writes[0])
        status, writes = self.run_step([[{"tag_name": "v1.4.1"}], [self.draft]])
        self.assertEqual(status, 0)
        self.assertEqual([line.split()[:3] for line in writes],
                         [["release", "upload", self.tag], ["release", "edit", self.tag]])
