-- MariaDB deterministic padding variant; original migration checksum remains authoritative.
-- Short-lived artifact verification lease, strictly non-destructive.
-- Only approved backup metadata is eligible. Byte-level validation must be done by the Agent.
CREATE TABLE IF NOT EXISTS website_retention_verifications (
 verification_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 backup_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 state VARCHAR(24) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'queued',
 requested_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 lease_token CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 lease_until_utc DATETIME(6) NULL,
 finished_utc DATETIME(6) NULL,
 evidence_sha256 CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 error_code VARCHAR(80) CHARACTER SET ascii COLLATE ascii_bin NULL,
 active_site CHAR(36) CHARACTER SET ascii COLLATE ascii_bin
 GENERATED ALWAYS AS (CASE WHEN state IN ('queued','leased','needsAttention') THEN RTRIM(site_id) ELSE NULL END) PERSISTENT,
 PRIMARY KEY (verification_id),
 UNIQUE KEY ux_retention_active_verification(active_site),
 KEY ix_retention_verify_queue(state,created_utc),
 CONSTRAINT fk_retention_verify_site FOREIGN KEY(site_id) REFERENCES hosting_websites(site_id),
 CONSTRAINT fk_retention_verify_backup FOREIGN KEY(backup_id) REFERENCES hosting_backup_sets(backup_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
