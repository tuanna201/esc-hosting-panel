-- Fresh disposable test database only. Apply exactly once after 002_jobs.sql.
ALTER TABLE provisioning_jobs
 ADD COLUMN lease_token CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 ADD COLUMN lease_until_utc DATETIME(6) NULL,
 ADD COLUMN attempt INT NOT NULL DEFAULT 0,
 ADD KEY ix_jobs_server_state (server_id, platform, state, created_utc);
