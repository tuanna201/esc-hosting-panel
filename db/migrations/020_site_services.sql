-- v0.3 site services: file operations, transfer access, web rules and scheduled tasks.
-- All file paths are relative to the managed website document root.

CREATE TABLE IF NOT EXISTS website_file_operations (
 operation_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 actor_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 operation_kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 relative_path VARCHAR(512) NOT NULL,
 destination_path VARCHAR(512) NULL,
 content_payload MEDIUMBLOB NULL,
 state VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'queued',
 created_utc DATETIME(6) NOT NULL,
 lease_token CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 lease_until_utc DATETIME(6) NULL,
 finished_utc DATETIME(6) NULL,
 result_payload MEDIUMBLOB NULL,
 error_code VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 PRIMARY KEY (operation_id),
 KEY ix_file_site_created (site_id,created_utc),
 KEY ix_file_worker (state,lease_until_utc,created_utc),
 CONSTRAINT fk_file_operation_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS website_transfer_access (
 access_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 protocol VARCHAR(8) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 login_name VARCHAR(64) CHARACTER SET ascii COLLATE ascii_general_ci NOT NULL,
 ssh_public_key VARCHAR(2048) NULL,
 enabled BOOLEAN NOT NULL DEFAULT 0,
 created_utc DATETIME(6) NOT NULL,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (access_id),
 UNIQUE KEY ux_transfer_login (login_name),
 UNIQUE KEY ux_transfer_site_protocol (site_id,protocol),
 CONSTRAINT fk_transfer_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS website_http_rules (
 rule_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 rule_kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 source_path VARCHAR(256) NOT NULL,
 target_value VARCHAR(2048) NOT NULL,
 status_code SMALLINT UNSIGNED NULL,
 enabled BOOLEAN NOT NULL DEFAULT 1,
 created_utc DATETIME(6) NOT NULL,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (rule_id),
 KEY ix_http_rule_site (site_id,rule_kind,created_utc),
 CONSTRAINT fk_http_rule_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS website_scheduled_tasks (
 task_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 task_name VARCHAR(96) NOT NULL,
 action_kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 action_value VARCHAR(512) NOT NULL,
 schedule_kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 schedule_value VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 enabled BOOLEAN NOT NULL DEFAULT 0,
 created_utc DATETIME(6) NOT NULL,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (task_id),
 UNIQUE KEY ux_task_name (site_id,task_name),
 KEY ix_task_site (site_id,enabled),
 CONSTRAINT fk_task_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
