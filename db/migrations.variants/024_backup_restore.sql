-- MariaDB deterministic padding variant; original migration checksum remains authoritative.
CREATE TABLE IF NOT EXISTS hosting_backup_sets (
 backup_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 requested_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 scope_kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 state VARCHAR(20) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'queued',
 created_utc DATETIME(6) NOT NULL,
 completed_utc DATETIME(6) NULL,
 retention_until_utc DATETIME(6) NOT NULL,
 total_size_bytes BIGINT UNSIGNED NULL,
 manifest_sha256 CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 PRIMARY KEY (backup_id),
 KEY ix_backup_site_created (site_id,created_utc),
 CONSTRAINT fk_backup_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS hosting_backup_items (
 item_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 backup_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 item_kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 database_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 engine VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NULL,
 state VARCHAR(20) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'queued',
 size_bytes BIGINT UNSIGNED NULL,
 sha256 CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 storage_key VARCHAR(256) CHARACTER SET ascii COLLATE ascii_bin NULL,
 error_code VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 PRIMARY KEY (item_id),
 UNIQUE KEY ux_backup_database_item (backup_id,database_id),
 KEY ix_backup_items_backup (backup_id,item_kind),
 CONSTRAINT fk_backup_item_set FOREIGN KEY (backup_id) REFERENCES hosting_backup_sets(backup_id) ON DELETE CASCADE,
 CONSTRAINT fk_backup_item_database FOREIGN KEY (database_id) REFERENCES website_databases(database_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS hosting_backup_operations (
 operation_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 backup_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 actor_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 operation_kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 state VARCHAR(20) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'queued',
 created_utc DATETIME(6) NOT NULL,
 lease_token CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 lease_until_utc DATETIME(6) NULL,
 finished_utc DATETIME(6) NULL,
 error_code VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 active_backup CHAR(36) CHARACTER SET ascii COLLATE ascii_bin GENERATED ALWAYS AS
 (CASE WHEN state IN ('queued','leased','needsAttention') THEN RTRIM(backup_id) ELSE NULL END) PERSISTENT,
 PRIMARY KEY (operation_id),
 UNIQUE KEY ux_backup_active_operation (active_backup),
 KEY ix_backup_worker (state,lease_until_utc,created_utc),
 CONSTRAINT fk_backup_operation_set FOREIGN KEY (backup_id) REFERENCES hosting_backup_sets(backup_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
