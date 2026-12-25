-- Several FTPS accounts per website (Plesk "FTP Access"). Additive: existing rows keep working as the
-- "main" account (home = document root, read/write). SFTP stays one profile per site, enforced by a generated key.
ALTER TABLE website_transfer_access
 ADD KEY ix_transfer_site_protocol (site_id,protocol),
 ADD COLUMN home_dir VARCHAR(200) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT '' AFTER listen_port,
 ADD COLUMN permission VARCHAR(10) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'readwrite' AFTER home_dir,
 ADD COLUMN password_pending BOOLEAN NOT NULL DEFAULT 0 AFTER permission,
 ADD COLUMN password_issued_utc DATETIME(6) NULL AFTER password_pending,
 ADD COLUMN removal_requested_utc DATETIME(6) NULL AFTER password_issued_utc,
 ADD COLUMN removal_operation_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL AFTER removal_requested_utc,
 ADD COLUMN sftp_only TINYINT AS (IF(protocol='sftp',1,NULL)) PERSISTENT,
 DROP INDEX ux_transfer_site_protocol,
 ADD UNIQUE KEY ux_transfer_sftp_site (site_id,sftp_only);

-- Accounts that were already enabled keep the password they were given.
UPDATE website_transfer_access SET password_issued_utc=updated_utc WHERE protocol='ftp' AND enabled=1;

-- Default logins reserved before this change were "esc"+24 hex (27 characters), longer than the 20 a Windows account
-- may have. Those that were never activated have no Windows account yet, so they are shortened; activated ones stay.
UPDATE website_transfer_access SET login_name=CONCAT('esc',SUBSTRING(login_name,4,17))
WHERE protocol='ftp' AND enabled=0 AND password_issued_utc IS NULL AND CHAR_LENGTH(login_name)=27 AND login_name REGEXP '^esc[0-9a-f]{24}$';
