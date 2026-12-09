-- New dedicated test database only. No worker executes these jobs yet.
CREATE TABLE IF NOT EXISTS provisioning_jobs (
  job_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  tenant_id VARCHAR(128) NOT NULL,
  actor_id VARCHAR(128) NOT NULL,
  server_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  platform VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  schema_version INT NOT NULL,
  idempotency_key VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  request_hash CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  site_name VARCHAR(63) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  hostname VARCHAR(253) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  port INT NOT NULL,
  state VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  created_utc DATETIME(6) NOT NULL,
  PRIMARY KEY (job_id),
  UNIQUE KEY ux_job_idempotency (tenant_id, idempotency_key),
  KEY ix_job_state_created (state, created_utc)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
