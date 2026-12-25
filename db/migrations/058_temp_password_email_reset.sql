-- Administrator-issued temporary password. While must_change_password=1 the account can sign in but every API
-- except change-password, /auth/me, session extend and logout is refused until the owner picks a new password.
ALTER TABLE panel_accounts
 ADD COLUMN IF NOT EXISTS must_change_password BOOLEAN NOT NULL DEFAULT 0;

-- Outgoing mail settings edited from the admin UI (single row). The SMTP password is stored encrypted (AES-GCM) and
-- is never returned by any API. ESC_PANEL_SMTP_* environment variables override this row.
CREATE TABLE IF NOT EXISTS mail_settings (
 settings_id TINYINT UNSIGNED NOT NULL,
 smtp_host VARCHAR(255) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 smtp_port INT UNSIGNED NOT NULL,
 tls_mode VARCHAR(8) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 smtp_username VARCHAR(255) NULL,
 smtp_password_enc VARBINARY(1100) NULL,
 from_address VARCHAR(254) NOT NULL,
 from_name VARCHAR(100) NULL,
 updated_utc DATETIME(6) NOT NULL,
 updated_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 PRIMARY KEY (settings_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

-- Single-use password-reset links. Only the SHA-256 digest of the token is stored.
CREATE TABLE IF NOT EXISTS password_reset_tokens (
 token_digest BINARY(32) NOT NULL,
 account_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 expires_utc DATETIME(6) NOT NULL,
 used_utc DATETIME(6) NULL,
 PRIMARY KEY (token_digest),
 KEY ix_reset_tokens_account (account_id, created_utc),
 CONSTRAINT fk_reset_token_account FOREIGN KEY (account_id) REFERENCES panel_accounts(account_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=ascii COLLATE=ascii_bin;
