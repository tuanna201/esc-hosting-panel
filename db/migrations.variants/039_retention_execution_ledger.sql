-- MariaDB deterministic padding variant; original migration checksum remains authoritative.
-- Staged retention execution ledger. Never infer authorization from elapsed time alone.
CREATE TABLE IF NOT EXISTS website_retention_executions (
 execution_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 action_kind VARCHAR(24) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 state VARCHAR(24) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'preflight',
 initiated_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 approved_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 created_utc DATETIME(6) NOT NULL,
 updated_utc DATETIME(6) NOT NULL,
 finished_utc DATETIME(6) NULL,
 error_code VARCHAR(80) CHARACTER SET ascii COLLATE ascii_bin NULL,
 active_site CHAR(36) CHARACTER SET ascii COLLATE ascii_bin
 GENERATED ALWAYS AS (CASE WHEN state IN ('preflight','staged','executing','needsAttention') THEN RTRIM(site_id) ELSE NULL END) PERSISTENT,
 PRIMARY KEY(execution_id),
 UNIQUE KEY ux_retention_active_site(active_site),
 KEY ix_retention_execution_site(site_id,created_utc),
 CONSTRAINT fk_retention_execution_site FOREIGN KEY(site_id) REFERENCES hosting_websites(site_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS website_retention_execution_steps (
 execution_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 step_kind VARCHAR(24) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 state VARCHAR(24) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'pending',
 started_utc DATETIME(6) NULL,
 finished_utc DATETIME(6) NULL,
 evidence_sha256 CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 error_code VARCHAR(80) CHARACTER SET ascii COLLATE ascii_bin NULL,
 PRIMARY KEY(execution_id,step_kind),
 CONSTRAINT fk_retention_step_execution FOREIGN KEY(execution_id)
 REFERENCES website_retention_executions(execution_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
