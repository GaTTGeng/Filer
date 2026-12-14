CREATE TABLE IF NOT EXISTS domain_renewals (
  domain TEXT PRIMARY KEY,
  expires_at TEXT,
  days_remaining INTEGER,
  last_checked_at TEXT NOT NULL,
  last_action TEXT NOT NULL,
  last_result TEXT NOT NULL
);
