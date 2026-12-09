-- Alpha migration: apply using the existing migration runner in an isolated test database.
CREATE TABLE IF NOT EXISTS panel_sessions (
 session_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 account_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 expires_utc DATETIME(6) NOT NULL,
 revoked_utc DATETIME(6) NULL,
 PRIMARY KEY (session_id),
 KEY ix_sessions_account (account_id, expires_utc),
 CONSTRAINT fk_sessions_account FOREIGN KEY (account_id) REFERENCES panel_accounts(account_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
