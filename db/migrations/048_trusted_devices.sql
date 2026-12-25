-- Trusted ("remember this device") sign-in. The browser keeps a random secret in an
-- HttpOnly cookie; only its SHA-256 digest is stored here. A device can be revoked
-- individually and is revoked together with the account's sessions on password reset,
-- role/tenant change, MFA change or account disable.
CREATE TABLE IF NOT EXISTS panel_trusted_devices (
 device_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 account_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 secret_digest BINARY(32) NOT NULL,
 label VARCHAR(80) NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 last_used_utc DATETIME(6) NOT NULL,
 mfa_verified_utc DATETIME(6) NOT NULL,
 expires_utc DATETIME(6) NOT NULL,
 revoked_utc DATETIME(6) NULL,
 PRIMARY KEY (device_id),
 KEY ix_trusted_devices_account (account_id, revoked_utc, expires_utc),
 CONSTRAINT fk_trusted_device_account FOREIGN KEY (account_id) REFERENCES panel_accounts(account_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
ALTER TABLE panel_sessions
 ADD COLUMN device_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 ADD KEY ix_sessions_device (device_id);
