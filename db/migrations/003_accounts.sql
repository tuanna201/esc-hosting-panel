-- Apply only to a dedicated test database, after 001_audit.sql.
CREATE TABLE IF NOT EXISTS panel_accounts (
 account_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 username VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 password_hash VARCHAR(512) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 role_name VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 enabled BOOLEAN NOT NULL DEFAULT 1,
 created_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (account_id), UNIQUE KEY ux_accounts_username (username)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
