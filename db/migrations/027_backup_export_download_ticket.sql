ALTER TABLE hosting_backup_exports
 ADD COLUMN download_token_hash BINARY(32) NULL AFTER sha256,
 ADD COLUMN download_token_expires_utc DATETIME(6) NULL AFTER download_token_hash,
 ADD COLUMN last_download_utc DATETIME(6) NULL AFTER download_token_expires_utc;
