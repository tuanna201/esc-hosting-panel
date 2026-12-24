-- Alpha: encrypted TOTP enrollment state. Never store plaintext secrets.
CREATE TABLE IF NOT EXISTS account_totp (
 account_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 encrypted_secret VARBINARY(128) NOT NULL,
 key_version SMALLINT UNSIGNED NOT NULL,
 enabled BOOLEAN NOT NULL DEFAULT 0,
 last_counter BIGINT NOT NULL DEFAULT -1,
 created_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (account_id),
 CONSTRAINT fk_totp_account FOREIGN KEY (account_id) REFERENCES panel_accounts(account_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
