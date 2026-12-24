CREATE TABLE IF NOT EXISTS website_github_deployments (
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 repo_owner VARCHAR(100) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 repo_name VARCHAR(100) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 branch_name VARCHAR(100) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 enabled BOOLEAN NOT NULL DEFAULT 1,
 trigger_prefix VARCHAR(20) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 trigger_sha256 BINARY(32) NOT NULL,
 created_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 updated_utc DATETIME(6) NOT NULL,
 last_deployed_commit CHAR(40) CHARACTER SET ascii COLLATE ascii_bin NULL,
 last_deployed_utc DATETIME(6) NULL,
 PRIMARY KEY (site_id),
 UNIQUE KEY ux_github_trigger_sha (trigger_sha256),
 CONSTRAINT fk_github_deployment_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS website_github_deploy_jobs (
 job_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 actor_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 requested_commit CHAR(40) CHARACTER SET ascii COLLATE ascii_bin NULL,
 deployed_commit CHAR(40) CHARACTER SET ascii COLLATE ascii_bin NULL,
 state VARCHAR(20) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'queued',
 idempotency_key VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 error_code VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 created_utc DATETIME(6) NOT NULL,
 lease_token CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 lease_until_utc DATETIME(6) NULL,
 finished_utc DATETIME(6) NULL,
 PRIMARY KEY (job_id),
 UNIQUE KEY ux_github_deploy_idempotency (site_id,idempotency_key),
 KEY ix_github_deploy_worker (state,lease_until_utc,created_utc),
 KEY ix_github_deploy_history (site_id,created_utc),
 CONSTRAINT fk_github_deploy_job_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
