import contextlib
import io
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import cloudflare_migration_gate as gate


class MigrationGateTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.repo = Path(tmp.name)
        self.git("init", "-q")
        for key, root in gate.SERVICES.items():
            worker = self.repo / root
            (worker / "migrations").mkdir(parents=True)
            (worker / "wrangler.toml").write_text(
                f'[[d1_databases]]\nbinding = "DB"\ndatabase_id = "{key}-db"\n'
            )
            (worker / "migrations/0001_init.sql").write_text("SELECT 1;")
        self.commit()

    def git(self, *args):
        subprocess.run(["git", "-C", str(self.repo), *args], check=True, capture_output=True)

    def commit(self):
        self.git("add", ".")
        self.git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                 "-c", "commit.gpgsign=false", "commit", "-qm", "Fixture commit")

    def verify(self, service, value):
        with (patch.object(gate, "REPO", self.repo),
              patch("sys.argv", ["gate", service, "--verify"]),
              patch.dict(gate.os.environ, {"ACKNOWLEDGED_D1_MIGRATIONS": value}),
              contextlib.redirect_stdout(io.StringIO())):
            return gate.main()

    def test_pending_migration_keeps_blocking_later_service_only_push(self):
        feedback = gate.fingerprint(self.repo, "feedback")
        oauth = gate.fingerprint(self.repo, "google-oauth")
        self.assertEqual(self.verify("feedback", ""), 1)
        self.assertEqual(self.verify("feedback", feedback), 0)

        root = self.repo / gate.SERVICES["feedback"]
        (root / "migrations/0002_feature.sql").write_text("SELECT 2;")
        self.commit()
        self.assertEqual(self.verify("feedback", feedback), 1)
        self.assertEqual(self.verify("google-oauth", oauth), 0)

        (root / "worker.mjs").write_text("// unrelated Worker change")
        self.commit()
        self.assertEqual(self.verify("feedback", feedback), 1)
        new = gate.fingerprint(self.repo, "feedback")
        self.assertEqual(self.verify("feedback", new), 0)

    def test_fingerprint_uses_committed_files_and_database_identity(self):
        service = "google-oauth"
        root = self.repo / gate.SERVICES[service]
        old = gate.fingerprint(self.repo, service)
        (root / "migrations/0001_init.sql").write_text("SELECT 3;")
        self.assertEqual(gate.fingerprint(self.repo, service), old)
        self.commit()
        new = gate.fingerprint(self.repo, service)
        self.assertNotEqual(new, old)

        cfg = root / "wrangler.toml"
        cfg.write_text(cfg.read_text().replace("google-oauth-db", "other-db"))
        self.commit()
        self.assertEqual(self.verify(service, new), 1)


if __name__ == "__main__":
    unittest.main()
