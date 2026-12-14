"""Publish a commit-bound GitHub prerelease or receive it in an isolated static mirror."""

import datetime as dt
import hashlib
import io
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile


def require(condition, message):
    if not condition:
        raise ValueError(message)


def names(tag, sha):
    version, _, suffix = tag.partition("-")
    require(re.fullmatch(r"[a-f0-9]{40}", sha) and
            re.fullmatch(r"v[0-9]+\.[0-9]+\.[0-9]+", version) and
            suffix in ("pre.g" + sha[:6], "release.g" + sha[:12]),
            "Preview tag is not bound to the specified commit")
    return [f"Filer-{tag[1:]}-win-x64-{suffix}" for suffix in ("setup.exe", "portable.zip")]


def verify(folder, files):
    manifest = folder / "SHA256SUMS.txt"
    require(manifest.stat().st_size <= 4096, "Oversized checksum manifest")
    expected = []
    for name in files:
        with (folder / name).open("rb") as stream:
            digest = hashlib.file_digest(stream, "sha256").hexdigest()
        expected.append(f"{digest}  {name}")
    require(sorted(manifest.read_text("utf-8").splitlines()) == sorted(expected),
            "SHA256SUMS.txt does not match the expected preview artifacts")


def gh(*args, allow_missing=False):
    result = subprocess.run(["gh", *args], capture_output=True, text=True)
    if allow_missing and result.returncode and "HTTP 404" in result.stderr:
        return None
    result.check_returncode()
    return result.stdout


def lookup(tag, sha):
    repo = os.environ["GITHUB_REPOSITORY"]
    ref = gh("api", f"repos/{repo}/git/ref/tags/{tag}", allow_missing=True)
    if ref is not None:
        require(json.loads(ref)["object"]["sha"] == sha, "Tag already points to a different commit")
    response = gh("api", f"repos/{repo}/releases/tags/{tag}", allow_missing=True)
    if response is None:
        return None
    release = json.loads(response)
    require(ref is not None and release["tag_name"] == tag and release["target_commitish"] == sha
            and release["prerelease"] and not release["draft"] and release["published_at"]
            and sha in release["body"], "Refusing to replace a draft, another commit or a stable release")
    require(sorted(a["name"] for a in release["assets"]) == sorted(names(tag, sha) + ["SHA256SUMS.txt"]),
            "Unexpected published assets")
    return release


def managed_preview(release):
    """Recognize only complete, commit-bound releases created by this pipeline."""
    if not isinstance(release, dict):
        return False
    tag, sha = release.get("tag_name"), release.get("target_commitish")
    release_id, body = release.get("id"), release.get("body")
    if (not isinstance(tag, str) or not isinstance(sha, str) or
            release.get("prerelease") is not True or release.get("draft") is not False or
            type(release_id) is not int or release_id <= 0 or
            not isinstance(body, str) or f"Commit: {sha}" not in body.splitlines()):
        return False
    try:
        order(release)
        expected = sorted(names(tag, sha) + ["SHA256SUMS.txt"])
        return sorted(a["name"] for a in release["assets"]) == expected
    except (KeyError, TypeError, ValueError):
        return False


def published_previews():
    repo = os.environ["GITHUB_REPOSITORY"]
    pages = json.loads(gh("api", "--paginate", "--slurp", f"repos/{repo}/releases?per_page=100"))
    return [release for page in pages for release in page if managed_preview(release)]


def is_ancestor(earlier, later):
    if earlier == later:
        return False
    repo = os.environ["GITHUB_REPOSITORY"]
    status = gh("api", f"repos/{repo}/compare/{earlier}...{later}", "--jq", ".status").strip()
    require(status in ("ahead", "behind", "identical", "diverged"), "Unknown commit relationship")
    return status == "ahead"


def still_managed(record):
    # Revalidate the tag ref, release ID and readiness; the list may race a manual edit.
    current = lookup(record["tag_name"], record["target_commitish"])
    return managed_preview(current) and current["id"] == record["id"]


def publish(tag, sha, folder):
    files = names(tag, sha)
    old = published_previews()
    for existing in old:
        if is_ancestor(sha, existing["target_commitish"]) and still_managed(existing):
            print(f"Not publishing {tag}: a newer main-line preview is already available.")
            return False

    current = lookup(tag, sha)
    if current is None:
        verify(folder, files)
        gh("release", "create", tag, "--repo", os.environ["GITHUB_REPOSITORY"],
           "--title", f"Filer {tag} (Windows preview)", "--notes", f"Windows preview\n\nCommit: {sha}",
           "--target", sha, "--prerelease", "--latest=false",
           *(str(folder / f) for f in [*files, "SHA256SUMS.txt"]))
        current = lookup(tag, sha)
    else:
        print(f"Reusing published preview {tag}")
    require(managed_preview(current), "Publication could not be confirmed")

    # Runs under the repository-wide preview publication lock. Delete Releases by ID,
    # not Git tags. Do not wait for or change any domestic-mirror state.
    repo = os.environ["GITHUB_REPOSITORY"]
    for existing in old:
        try:
            if (existing["id"] != current["id"] and
                    is_ancestor(existing["target_commitish"], sha) and still_managed(existing)):
                gh("api", "--method", "DELETE", f"repos/{repo}/releases/{existing['id']}", allow_missing=True)
                print(f"Retired preview release {existing['tag_name']}")
        except (KeyError, TypeError, ValueError, subprocess.CalledProcessError):
            # The new preview is already available. A cleanup failure should not
            # block its mirror job; the next current publish can retry the cleanup.
            print(f"::warning::Could not retire preview release {existing['tag_name']}")
    return True


def bundle(tag, sha, output):
    files = names(tag, sha)
    release = lookup(tag, sha)
    require(release is not None, "Preview has not been published")
    # A retry may rebuild different bytes. Only mirror the immutable published artifacts.
    with tempfile.TemporaryDirectory() as tmp:
        folder = Path(tmp)
        gh("release", "download", tag, "--repo", os.environ["GITHUB_REPOSITORY"], "--dir", tmp)
        verify(folder, files)
        meta = {key: release[key] for key in ("tag_name", "target_commitish", "id", "published_at")}
        data = json.dumps(meta).encode()
        with tarfile.open(fileobj=output, mode="w|") as archive:
            header = tarfile.TarInfo("meta.json")
            header.size = len(data)
            archive.addfile(header, io.BytesIO(data))
            for name in [*files, "SHA256SUMS.txt"]:
                archive.add(folder / name, arcname=name, recursive=False)


def order(meta):
    stamp = dt.datetime.fromisoformat(meta["published_at"])
    require(stamp.tzinfo is not None and isinstance(meta["id"], int) and meta["id"] > 0,
            "Missing publication order")
    return stamp, meta["id"]


def receive(source, root, public_url):
    import fcntl

    require(root.name == "preview" and re.fullmatch(r"https://[^?#]+/preview", public_url),
            "A distinct HTTPS preview root is required")
    releases = root / "releases"
    downloads = releases / "download"
    tags = releases / "tags"
    downloads.mkdir(parents=True, exist_ok=True)
    tags.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=root) as tmp:
        staging = Path(tmp)
        assets = staging / "assets"
        assets.mkdir(mode=0o755)
        with tarfile.open(fileobj=source, mode="r|") as archive:
            first = archive.next()
            require(first and first.name == "meta.json" and first.isfile() and first.size <= 4096,
                    "Expected preview metadata")
            meta = json.load(archive.extractfile(first))
            tag, sha = meta["tag_name"], meta["target_commitish"]
            files = names(tag, sha)
            order(meta)
            allowed = set(files + ["SHA256SUMS.txt"])
            while (entry := archive.next()) is not None:
                require(entry.name in allowed and entry.isfile() and 0 < entry.size <= 1024**3,
                        "Duplicate, oversized or unexpected asset")
                allowed.remove(entry.name)
                path = assets / entry.name
                with path.open("xb") as dst:
                    shutil.copyfileobj(archive.extractfile(entry), dst)
                require(path.stat().st_size == entry.size, "Truncated asset")
            require(not allowed, "Incomplete preview bundle")
        verify(assets, files)
        public = {
            "tag_name": tag, "target_commitish": sha, "id": meta["id"], "published_at": meta["published_at"],
            "name": f"Filer {tag} (Windows preview)", "body": f"Commit: {sha}",
            "prerelease": True, "draft": False,
            "html_url": f"https://github.com/GaTTGeng/Filer/releases/tag/{tag}",
            "assets": [{"name": name, "size": (assets / name).stat().st_size,
                        "browser_download_url": f"{public_url}/releases/download/{tag}/{name}"}
                       for name in [*files, "SHA256SUMS.txt"]],
        }
        metadata = json.dumps(public, sort_keys=True)
        with (root / ".publish.lock").open("a") as guard:
            fcntl.flock(guard, fcntl.LOCK_EX)
            destination = downloads / tag
            tag_file = tags / tag
            if tag_file.exists():
                require(tag_file.read_text() == metadata, "Conflicting immutable preview metadata")
            if destination.exists():
                verify(destination, files)
                require((destination / "SHA256SUMS.txt").read_bytes() == (assets / "SHA256SUMS.txt").read_bytes(),
                        "Conflicting immutable preview assets")
            else:
                assets.rename(destination)
            for file in (tag_file, releases / "latest"):
                if file.exists() and order(json.loads(file.read_text())) >= order(public):
                    continue
                temporary = staging / "index.json"
                temporary.write_text(metadata)
                temporary.replace(file)


if __name__ == "__main__":
    match sys.argv[1:]:
        case ["publish", tag, sha, folder]:
            retained = publish(tag, sha, Path(folder))
            if output := os.environ.get("GITHUB_OUTPUT"):
                with open(output, "a", encoding="utf-8") as fp:
                    fp.write(f"retained={str(retained).lower()}\n")
        case ["bundle", tag, sha]:
            bundle(tag, sha, sys.stdout.buffer)
        case ["receive", directory, public_url]:
            receive(sys.stdin.buffer, Path(directory), public_url)
        case _:
            raise SystemExit("Expected publish TAG SHA DIR, bundle TAG SHA, or receive ROOT HTTPS_URL")
