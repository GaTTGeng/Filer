"""Resolve the next Filer preview base from published stable releases on main."""
import json
import os
import re
import subprocess
import sys


STABLE = re.compile(r"v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)")


def output(*command):
    return subprocess.check_output(command, text=True, encoding="utf-8").strip()


def resolve(sha, releases):
    history = output("git", "rev-list", "--first-parent", sha).splitlines()
    positions = {commit: index for index, commit in enumerate(history)}
    tags = output("git", "tag", "--list").splitlines()
    published = {
        release["tag_name"] for release in releases
        if release.get("draft") is False and release.get("prerelease") is False
        and release.get("published_at") and STABLE.fullmatch(release.get("tag_name") or "")
    }
    candidates = []
    for tag in published.intersection(tags):
        commit = output("git", "rev-parse", "refs/tags/" + tag + "^{commit}")
        if commit in positions:
            candidates.append((-positions[commit], tuple(map(int, STABLE.fullmatch(tag).groups()))))
    if not candidates:
        raise ValueError("No published stable release on the preview commit's main history")
    _, (major, minor, patch) = max(candidates)
    base = f"{major}.{minor}.{patch + 1}"
    suffix = "-release.g" + sha[:12]
    tag = "v" + base + suffix
    if any(existing.endswith(suffix) and existing != tag for existing in tags):
        raise ValueError("This commit already has a different preview tag; dispatch from a newer main commit")
    return base


def main():
    sha = sys.argv[1]
    if not re.fullmatch(r"[a-f0-9]{40}", sha) or output("git", "rev-parse", "HEAD") != sha:
        raise ValueError("Invalid preview checkout")
    if output("git", "rev-parse", "--is-shallow-repository") != "false":
        raise ValueError("Resolving a preview version requires full Git history")
    repo = os.environ["GITHUB_REPOSITORY"]
    pages = json.loads(output("gh", "api", "--paginate", "--slurp", f"repos/{repo}/releases?per_page=100"))
    if not isinstance(pages, list) or any(not isinstance(page, list) for page in pages):
        raise ValueError("Invalid GitHub Releases response")
    print(resolve(sha, [release for page in pages for release in page]))


if __name__ == "__main__":
    main()
