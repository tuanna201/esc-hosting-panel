CREATE TABLE IF NOT EXISTS account_login_limits (
 account_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 window_started_utc DATETIME(6) NOT NULL,
 attempt_count INT UNSIGNED NOT NULL,
 PRIMARY KEY (account_id),
 CONSTRAINT fk_login_limit_account FOREIGN KEY (account_id) REFERENCES panel_accounts(account_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
