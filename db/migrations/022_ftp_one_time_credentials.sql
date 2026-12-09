ALTER TABLE website_transfer_access
 ADD COLUMN listen_port SMALLINT UNSIGNED NULL AFTER ssh_public_key;

CREATE TABLE IF NOT EXISTS transfer_one_time_secrets (
 access_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 encrypted_secret VARBINARY(192) NOT NULL,
 key_version SMALLINT UNSIGNED NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 expires_utc DATETIME(6) NOT NULL,
 consumed_utc DATETIME(6) NULL,
 PRIMARY KEY (access_id),
 CONSTRAINT fk_transfer_secret_access FOREIGN KEY (access_id) REFERENCES website_transfer_access(access_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
