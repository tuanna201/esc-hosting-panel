-- MariaDB deterministic padding variant; original migration checksum remains authoritative.
-- Separate from schema-version-1 create jobs so legacy agents cannot claim these.
CREATE TABLE IF NOT EXISTS website_operations (
 operation_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 actor_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 operation_kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 state VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'queued',
 idempotency_key VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 lease_token CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 lease_until_utc DATETIME(6) NULL,
 finished_utc DATETIME(6) NULL,
 active_site CHAR(36) CHARACTER SET ascii COLLATE ascii_bin GENERATED ALWAYS AS
 (CASE WHEN state IN ('queued','leased','needsAttention') THEN RTRIM(site_id) ELSE NULL END) PERSISTENT,
 PRIMARY KEY (operation_id),
 UNIQUE KEY ux_site_operation_active (active_site),
 UNIQUE KEY ux_site_operation_request (site_id,idempotency_key),
 KEY ix_site_operation_history (site_id,created_utc),
 CONSTRAINT fk_operation_website FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
