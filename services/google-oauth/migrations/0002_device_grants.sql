-- A device can mount several accounts, each with its own signed refresh grant.
-- Old device rows cannot prove token ownership: retain them for audit only.
CREATE TABLE device_grants (
  device_id TEXT NOT NULL,
  refresh_token_hash TEXT NOT NULL CHECK (length(refresh_token_hash) = 64),
  user_email TEXT NOT NULL,
  google_sub TEXT NOT NULL,
  public_key_spki TEXT NOT NULL,
  device_label TEXT,
  created_at TEXT NOT NULL,
  last_used_at TEXT NOT NULL,
  revoked INTEGER NOT NULL DEFAULT 0,
  PRIMARY KEY (device_id, refresh_token_hash),
  FOREIGN KEY (user_email) REFERENCES allowed_users(email) ON DELETE CASCADE
);

CREATE INDEX idx_device_grants_user ON device_grants (user_email, revoked, device_id);
UPDATE user_devices SET revoked = 1 WHERE revoked = 0;
