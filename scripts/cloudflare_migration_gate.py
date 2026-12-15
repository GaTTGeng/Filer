"""Fingerprint the committed D1 migration set without using deployment credentials."""

import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import subprocess
import sys
import tomllib

SERVICES = {
    "feedback": "services/feedback/worker",
    "google-oauth": "services/google-oauth",
}
REPO = Path(__file__).resolve().parents[1]


def fingerprint(repo: Path, service: str) -> str:
    def git(*args: str) -> bytes:
        return subprocess.check_output(["git", "-C", str(repo), *args])

    root = SERVICES[service]
    revision = git("rev-parse", "HEAD").decode().strip()
    config = tomllib.loads(git("show", f"{revision}:{root}/wrangler.toml").decode())
    db, = (db for db in config["d1_databases"] if db["binding"] == "DB")
    directory = PurePosixPath(db.get("migrations_dir", "migrations"))
    if directory.is_absolute() or ".." in directory.parts or str(directory) == ".":
        raise ValueError("invalid migrations directory")

    folder = f"{root}/{directory}"
    entries = git("ls-tree", "-rz", revision, "--", folder).split(b"\0")
    migrations = []
    for entry in filter(None, entries):
        meta, name = entry.split(b"\t", 1)
        relative = name.decode().removeprefix(folder + "/")
        if not relative.endswith(".sql"):
            continue
        mode, kind, oid = meta.decode().split()
        if kind != "blob" or mode not in {"100644", "100755"}:
            raise ValueError("migration is not a regular file")
        migrations.append((relative, hashlib.sha256(git("cat-file", "blob", oid)).hexdigest()))
    if not migrations:
        raise ValueError("no committed SQL migrations")
    payload = [service, db["database_id"], db.get("migrations_table", "d1_migrations"), sorted(migrations)]
    return hashlib.sha256(json.dumps(payload, separators=(",", ":")).encode()).hexdigest()


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("service", choices=SERVICES)
    parser.add_argument("--verify", action="store_true")
    args = parser.parse_args()
    try:
        expected = fingerprint(REPO, args.service)
    except (KeyError, ValueError, OSError, subprocess.CalledProcessError) as exc:
        print(f"Could not determine the D1 migration fingerprint: {exc}", file=sys.stderr)
        return 1

    if not args.verify:
        print(expected)
        return 0
    if os.environ.get("ACKNOWLEDGED_D1_MIGRATIONS", "").strip().lower() != expected:
        print(f"::error::D1 deploy blocked for {args.service}. Verify remote migrations and acknowledge fingerprint {expected}.")
        return 1
    print(f"D1 migration fingerprint acknowledged for {args.service}.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
