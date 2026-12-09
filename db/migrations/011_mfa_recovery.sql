CREATE TABLE IF NOT EXISTS account_recovery_codes (
 account_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 code_digest BINARY(32) NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 used_utc DATETIME(6) NULL,
 PRIMARY KEY (account_id,code_digest),
 CONSTRAINT fk_recovery_account FOREIGN KEY (account_id) REFERENCES panel_accounts(account_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
