"""Offline publication and mirror fixtures. Never publishes a release or opens SSH."""

import hashlib
import io
import json
from pathlib import Path
import shutil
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
        self.tag = "v1.2.0-release.g" + self.sha[:12]

    def build(self, tag, sha):
        files = preview.names(tag, sha)
        for name in files:
            (self.assets / name).write_bytes(name.encode())
        (self.assets / "SHA256SUMS.txt").write_text("".join(
            f"{hashlib.sha256(name.encode()).hexdigest()}  {name}\n" for name in files))

    def make_bundle(self, sha, published):
        tag = "v1.2.0-release.g" + sha[:12]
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
        with patch.object(preview, "lookup", side_effect=[None, {}, {}]), patch.object(preview, "gh") as gh:
            preview.publish(self.tag, self.sha, self.assets)
            preview.publish(self.tag, self.sha, self.assets)
            gh.assert_called_once()
            args = gh.call_args.args
            self.assertEqual(args[:3], ("release", "create", self.tag))
            self.assertIn("--prerelease", args)
            self.assertIn("--latest=false", args)
            self.assertEqual(args[args.index("--target") + 1], self.sha)
            self.assertIn(self.sha, args[args.index("--notes") + 1])

    def test_existing_tag_collision_fails_closed(self):
        with patch.object(preview, "gh", return_value=json.dumps({"object": {"sha": "b" * 40}})):
            with self.assertRaises(ValueError):
                preview.publish(self.tag, self.sha, self.assets)

    def test_missing_sha_or_corrupt_installers_do_not_publish(self):
        self.build(self.tag, self.sha)
        (self.assets / preview.names(self.tag, self.sha)[0]).write_bytes(b"damaged")
        with patch.object(preview, "lookup", return_value=None), patch.object(preview, "gh") as gh:
            for tag in (self.tag, "v1.2.0", self.tag.replace("ga", "gb")):
                with self.assertRaises(ValueError):
                    preview.publish(tag, self.sha, self.assets)
            gh.assert_not_called()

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
