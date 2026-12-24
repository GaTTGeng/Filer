"""Preview-version regression tests with real Git tag and history fixtures."""
import os
import subprocess
import tempfile
import unittest

from preview_version import resolve


def git(*args):
    return subprocess.check_output(["git", *args], text=True).strip()


def release(tag, **overrides):
    return {"tag_name": tag, "draft": False, "prerelease": False,
            "published_at": "2026-01-01T00:00:00Z", **overrides}


class PreviewVersionTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        original = os.getcwd()
        os.chdir(tmp.name)
        self.addCleanup(os.chdir, original)
        git("init", "-q", "-b", "main")
        git("config", "user.name", "Release fixture")
        git("config", "user.email", "release@example.invalid")
        self.base = self.commit("stable")
        git("tag", "-a", "v1.4.0", "-m", "stable")

    def commit(self, message):
        git("commit", "-q", "--allow-empty", "-m", message)
        return git("rev-parse", "HEAD")

    def test_preview_base_stays_until_next_stable(self):
        first = self.commit("first preview")
        self.assertEqual("1.4.1", resolve(first, [release("v1.4.0")]))
        git("tag", f"v1.4.1-release.g{first[:12]}")
        self.assertEqual("1.4.1", resolve(first, [release("v1.4.0")]))
        second = self.commit("second preview")
        self.assertEqual("1.4.1", resolve(second, [release("v1.4.0")]))
        git("tag", "v1.4.1")
        third = self.commit("after publishing stable")
        self.assertEqual("1.4.2", resolve(third, [release("v1.4.0"), release("v1.4.1")]))

    def test_ignores_drafts_prereleases_unpublished_and_other_branches(self):
        head = self.commit("main preview")
        for tag in ("v8.0.0", "v8.0.1", "v8.0.2", "v8.0.3-rc.1"):
            git("tag", tag)
        git("switch", "-q", "-c", "other", self.base)
        self.commit("unrelated release")
        git("tag", "v9.0.0")
        self.assertEqual("1.4.1", resolve(head, [
            release("v1.4.0"), release("v8.0.0", draft=True),
            release("v8.0.1", prerelease=True), release("v8.0.2", published_at=None),
            release("v8.0.3-rc.1"), release("v9.0.0"),
        ]))

    def test_refuses_a_second_preview_version_for_same_commit(self):
        head = self.commit("already previewed")
        git("tag", f"v1.4.0-release.g{head[:12]}")
        with self.assertRaisesRegex(ValueError, "different preview tag"):
            resolve(head, [release("v1.4.0")])

    def test_requires_published_stable_baseline(self):
        with self.assertRaisesRegex(ValueError, "No published stable release"):
            resolve(self.base, [release("v1.4.0", draft=True)])


if __name__ == "__main__":
    unittest.main()
