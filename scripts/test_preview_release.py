"""Offline publication and mirror fixtures. Never publishes a release or opens SSH."""

import hashlib
import io
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import preview_release as preview


@patch.dict("os.environ", {"GITHUB_REPOSITORY": "owner/repo"})
class PreviewTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.assets = self.root / "assets"
        self.assets.mkdir()
        self.url = "https://mirror.invalid/filer/updates/preview"
        self.sha = "a" * 40
        self.tag = "v1.2.0-pre.g" + self.sha[:6]

    def release(self, sha=None, release_id=7, *, legacy=False, **patches):
        sha = sha or self.sha
        tag = "v1.2.0-" + ("release.g" + sha[:12] if legacy else "pre.g" + sha[:6])
        result = {
            "id": release_id, "tag_name": tag, "target_commitish": sha,
            "body": f"Windows preview\n\nCommit: {sha}",
            "draft": False, "prerelease": True, "published_at": "2026-11-02T03:04:05Z",
            "assets": [{"name": n} for n in preview.names(tag, sha) + ["SHA256SUMS.txt"]],
        }
        return result | patches

    def build(self, tag, sha):
        files = preview.names(tag, sha)
        for name in files:
            (self.assets / name).write_bytes(name.encode())
        (self.assets / "SHA256SUMS.txt").write_text("".join(
            f"{hashlib.sha256(name.encode()).hexdigest()}  {name}\n" for name in files))

    def make_bundle(self, sha, published):
        tag = "v1.2.0-pre.g" + sha[:6]
        self.build(tag, sha)
        meta = {"tag_name": tag, "target_commitish": sha, "id": 3, "published_at": published}

        def fake_download(*args):
            self.assertEqual(args[:3], ("release", "download", tag))
            shutil.copytree(self.assets, args[-1], dirs_exist_ok=True)

        result = io.BytesIO()
        with patch.object(preview, "lookup", return_value=meta), patch.object(preview, "gh", fake_download):
            preview.bundle(tag, sha, result)
        result.seek(0)
        return result

    def test_exact_commit_prerelease_not_latest_and_idempotent(self):
        self.build(self.tag, self.sha)
        release = self.release()
        with (patch.object(preview, "published_previews", return_value=[]),
              patch.object(preview, "lookup", side_effect=[None, release, release]),
              patch.object(preview, "gh") as gh):
            self.assertTrue(preview.publish(self.tag, self.sha, self.assets))
            self.assertTrue(preview.publish(self.tag, self.sha, self.assets))
            gh.assert_called_once()
            args = gh.call_args.args
            self.assertEqual(args[:3], ("release", "create", self.tag))
            self.assertIn("--prerelease", args)
            self.assertIn("--latest=false", args)
            self.assertEqual(args[args.index("--target") + 1], self.sha)
            self.assertIn(self.sha, args[args.index("--notes") + 1])

    def test_existing_tag_collision_fails_closed(self):
        with (patch.object(preview, "published_previews", return_value=[]),
              patch.object(preview, "gh", return_value=json.dumps({"object": {"sha": self.sha[:6] + "b" * 34}}))):
            with self.assertRaises(ValueError):
                preview.publish(self.tag, self.sha, self.assets)

    def test_only_an_exact_version_tag_can_collide(self):
        other_base = self.tag.replace("v1.2.0", "v1.3.0")
        with patch.object(preview, "gh", return_value=None) as gh:
            self.assertIsNone(preview.lookup(other_base, self.sha))
            self.assertEqual(gh.call_args_list[0].args, ("api", f"repos/owner/repo/git/ref/tags/{other_base}"))
        for tag in (self.tag + "0", self.tag[:-1], self.tag.replace("-pre.", "-release.")):
            with self.assertRaises(ValueError):
                preview.names(tag, self.sha)

    def test_missing_sha_or_corrupt_installers_do_not_publish(self):
        self.build(self.tag, self.sha)
        (self.assets / preview.names(self.tag, self.sha)[0]).write_bytes(b"damaged")
        with (patch.object(preview, "published_previews", return_value=[]),
              patch.object(preview, "lookup", return_value=None), patch.object(preview, "gh") as gh):
            for tag in (self.tag, "v1.2.0", self.tag.replace("ga", "gb")):
                with self.assertRaises(ValueError):
                    preview.publish(tag, self.sha, self.assets)
            gh.assert_not_called()

    def test_list_excludes_stable_drafts_unrelated_and_incomplete_previews(self):
        keep = self.release()
        other = [
            self.release("b" * 40, 8, prerelease=False),
            self.release("c" * 40, 9, draft=True),
            self.release("d" * 40, 10, body="Third-party prerelease"),
            self.release("e" * 40, 11, assets=[]),
            self.release("f" * 40, 12, tag_name="v1.2.0"),
        ]
        with patch.object(preview, "gh", return_value=json.dumps([[other[0]], other[1:] + [keep]])) as gh:
            self.assertEqual(preview.published_previews(), [keep])
            gh.assert_called_once_with("api", "--paginate", "--slurp", "repos/owner/repo/releases?per_page=100")

    def test_new_release_is_confirmed_before_deleting_only_older_releases(self):
        old = self.release("b" * 40, 8, legacy=True)
        divergent = self.release("c" * 40, 9)
        self.build(self.tag, self.sha)
        events = []

        def lookup(tag, sha):
            events.append(("verify", tag))
            if tag == self.tag:
                return self.release() if ("create", self.tag) in events else None
            return old

        def fake_gh(*args, **options):
            if args[:2] == ("release", "create"):
                events.append(("create", args[2]))
            else:
                self.assertEqual(args, ("api", "--method", "DELETE", "repos/owner/repo/releases/8"))
                self.assertEqual(options, {"allow_missing": True})
                events.append(("delete", 8))

        with (patch.object(preview, "published_previews", return_value=[old, divergent]),
              patch.object(preview, "is_ancestor", side_effect=lambda a, b: a == "b" * 40 and b == self.sha),
              patch.object(preview, "lookup", side_effect=lookup),
              patch.object(preview, "gh", side_effect=fake_gh)):
            self.assertTrue(preview.publish(self.tag, self.sha, self.assets))
        self.assertEqual(events, [("verify", self.tag), ("create", self.tag), ("verify", self.tag),
                                  ("verify", old["tag_name"]), ("delete", 8)])

    def test_late_retry_does_not_recreate_a_retired_release(self):
        newer = self.release("b" * 40, 8)
        with (patch.object(preview, "published_previews", return_value=[newer]),
              patch.object(preview, "is_ancestor", return_value=True),
              patch.object(preview, "lookup", return_value=newer),
              patch.object(preview, "gh") as gh):
            self.assertFalse(preview.publish(self.tag, self.sha, self.assets))
            gh.assert_not_called()

    def test_unconfirmed_new_publication_does_not_delete_previous(self):
        old = self.release("b" * 40, 8, legacy=True)
        self.build(self.tag, self.sha)
        with (patch.object(preview, "published_previews", return_value=[old]),
              patch.object(preview, "is_ancestor", return_value=False),
              patch.object(preview, "lookup", return_value=None), patch.object(preview, "gh") as gh):
            with self.assertRaisesRegex(ValueError, "could not be confirmed"):
                preview.publish(self.tag, self.sha, self.assets)
            gh.assert_called_once()
            self.assertEqual(gh.call_args.args[:3], ("release", "create", self.tag))

    def test_concurrent_manual_edit_never_deletes_replaced_identity(self):
        old = self.release("b" * 40, 8, legacy=True)
        changed = self.release("b" * 40, 90, legacy=True)
        with (patch.object(preview, "published_previews", return_value=[old]),
              patch.object(preview, "is_ancestor", side_effect=lambda a, b: b == self.sha),
              patch.object(preview, "lookup", side_effect=[self.release(), changed]),
              patch.object(preview, "gh") as gh):
            self.assertTrue(preview.publish(self.tag, self.sha, self.assets))
            gh.assert_not_called()

    def test_cleanup_failure_does_not_block_mirroring_new_preview(self):
        old = self.release("b" * 40, 8, legacy=True)
        with (patch.object(preview, "published_previews", return_value=[old]),
              patch.object(preview, "is_ancestor", side_effect=lambda a, b: b == self.sha),
              patch.object(preview, "lookup", side_effect=[self.release(), old]),
              patch.object(preview, "gh", side_effect=subprocess.CalledProcessError(1, "gh"))):
            self.assertTrue(preview.publish(self.tag, self.sha, self.assets))

    def test_atomic_mirror_only_advances_on_publication_order_and_never_writes_stable(self):
        (self.root / "releases").mkdir()
        stable = self.root / "releases/latest"
        stable.write_text("stable")
        for sha, day in [(self.sha, 2), ("f" * 40, 1), (self.sha, 2)]:
            data = self.make_bundle(sha, f"2026-11-0{day}T03:04:05Z")
            preview.receive(data, self.root / "preview", self.url)
        latest = json.loads((self.root / "preview/releases/latest").read_text())
        self.assertEqual(latest["target_commitish"], self.sha)
        self.assertTrue(latest["prerelease"])
        for asset in latest["assets"]:
            self.assertEqual(asset["browser_download_url"],
                             f"{self.url}/releases/download/{self.tag}/{asset['name']}")
        self.assertEqual(stable.read_text(), "stable")

    def test_damaged_bundle_preserves_previous_metadata(self):
        data = self.make_bundle(self.sha, "2026-11-02T03:04:05Z")
        preview.receive(data, self.root / "preview", self.url)
        latest = self.root / "preview/releases/latest"
        previous = latest.read_bytes()
        data = self.make_bundle("c" * 40, "2026-11-03T03:04:05Z")
        damaged = io.BytesIO(data.getvalue().replace(b"setup.exe\0", b"badname.x\0", 1))
        with self.assertRaises((ValueError, preview.tarfile.TarError)):
            preview.receive(damaged, self.root / "preview", self.url)
        self.assertEqual(latest.read_bytes(), previous)
        with self.assertRaises(ValueError):
            preview.receive(io.BytesIO(), self.root, self.url)
