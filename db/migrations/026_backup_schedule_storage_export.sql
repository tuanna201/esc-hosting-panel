CREATE TABLE IF NOT EXISTS server_backup_storage (
 server_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 provider VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'local',
 endpoint_url VARCHAR(512) NULL,
 region_name VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 bucket_name VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NULL,
 object_prefix VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'esc-hosting',
 enabled BOOLEAN NOT NULL DEFAULT 1,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (server_id),
 CONSTRAINT fk_backup_storage_server FOREIGN KEY (server_id) REFERENCES hosting_servers(server_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

ALTER TABLE hosting_backup_sets
 ADD COLUMN storage_provider VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'local' AFTER scope_kind,
 ADD COLUMN storage_endpoint VARCHAR(512) NULL AFTER storage_provider,
 ADD COLUMN storage_region VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL AFTER storage_endpoint,
 ADD COLUMN storage_bucket VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NULL AFTER storage_region,
 ADD COLUMN storage_prefix VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'esc-hosting' AFTER storage_bucket;

CREATE TABLE IF NOT EXISTS website_backup_schedules (
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 updated_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 scope_kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 cadence_kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 day_of_week TINYINT UNSIGNED NULL,
 time_utc TIME NOT NULL,
 retention_days SMALLINT UNSIGNED NOT NULL,
 enabled BOOLEAN NOT NULL DEFAULT 0,
 next_run_utc DATETIME(6) NULL,
 last_enqueued_utc DATETIME(6) NULL,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (site_id),
 KEY ix_backup_schedule_due (enabled,next_run_utc),
 CONSTRAINT fk_backup_schedule_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS hosting_backup_exports (
 export_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 backup_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 operation_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 requested_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 state VARCHAR(20) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'queued',
 created_utc DATETIME(6) NOT NULL,
 expires_utc DATETIME(6) NOT NULL,
 size_bytes BIGINT UNSIGNED NULL,
 sha256 CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 error_code VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 PRIMARY KEY (export_id),
 UNIQUE KEY ux_backup_export_operation (operation_id),
 KEY ix_backup_export_site (site_id,created_utc),
 KEY ix_backup_export_expiry (state,expires_utc),
 CONSTRAINT fk_backup_export_set FOREIGN KEY (backup_id) REFERENCES hosting_backup_sets(backup_id) ON DELETE CASCADE,
 CONSTRAINT fk_backup_export_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id),
 CONSTRAINT fk_backup_export_operation FOREIGN KEY (operation_id) REFERENCES hosting_backup_operations(operation_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
