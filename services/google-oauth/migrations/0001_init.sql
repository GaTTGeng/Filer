CREATE TABLE IF NOT EXISTS allowed_users (
  email TEXT PRIMARY KEY,
  google_sub TEXT UNIQUE,
  status TEXT NOT NULL DEFAULT 'approved',
  note TEXT,
  approved_at TEXT NOT NULL,
  updated_at TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS access_requests (
  email TEXT PRIMARY KEY,
  google_sub TEXT NOT NULL,
  display_name TEXT,
  note TEXT,
  status TEXT NOT NULL DEFAULT 'pending',
  requested_at TEXT NOT NULL,
  reviewed_at TEXT
);

CREATE TABLE IF NOT EXISTS user_devices (
  device_id TEXT PRIMARY KEY,
  user_email TEXT NOT NULL,
  google_sub TEXT NOT NULL,
  public_key_spki TEXT NOT NULL,
  device_label TEXT,
  created_at TEXT NOT NULL,
  last_used_at TEXT NOT NULL,
  revoked INTEGER NOT NULL DEFAULT 0,
  FOREIGN KEY (user_email) REFERENCES allowed_users(email) ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS idx_user_devices_sub ON user_devices (google_sub, revoked);

CREATE TABLE IF NOT EXISTS oauth_sessions (
  session_id TEXT PRIMARY KEY,
  state TEXT NOT NULL UNIQUE,
  stage TEXT NOT NULL,
  device_id TEXT NOT NULL,
  device_public_key_spki TEXT NOT NULL,
  client_ephemeral_pub_spki TEXT NOT NULL,
  device_label TEXT,
  claim_secret_hash TEXT NOT NULL,
  verified_email TEXT,
  verified_sub TEXT,
  verified_name TEXT,
  encrypted_payload TEXT,
  error_code TEXT,
  expires_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_oauth_sessions_expires ON oauth_sessions (expires_at);

CREATE TABLE IF NOT EXISTS admin_auth (
  id INTEGER PRIMARY KEY CHECK (id = 1),
  password_hash TEXT NOT NULL,
  salt TEXT NOT NULL,
  iterations INTEGER NOT NULL,
  updated_at TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS admin_sessions (
  token_hash TEXT PRIMARY KEY,
  expires_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_admin_sessions_expires ON admin_sessions (expires_at);

CREATE TABLE IF NOT EXISTS rate_limits (
  bucket_key TEXT PRIMARY KEY,
  window_min INTEGER NOT NULL,
  count INTEGER NOT NULL
);
