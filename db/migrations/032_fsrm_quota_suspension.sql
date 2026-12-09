ALTER TABLE hosting_subscriptions
 ADD COLUMN server_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NULL AFTER plan_id,
 ADD COLUMN quota_state VARCHAR(24) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'normal' AFTER status,
 ADD COLUMN quota_changed_utc DATETIME(6) NULL AFTER quota_state,
 ADD KEY ix_subscription_server (server_id),
 ADD CONSTRAINT fk_subscription_server FOREIGN KEY (server_id) REFERENCES hosting_servers(server_id);

ALTER TABLE website_operations
 ADD COLUMN operation_reason VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'manual' AFTER operation_kind;

CREATE TABLE IF NOT EXISTS subscription_fsrm_state (
 subscription_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 server_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 configured_quota_mb INT UNSIGNED NOT NULL,
 hard_limit BOOLEAN NOT NULL,
 status VARCHAR(24) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 error_code VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 reported_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (subscription_id),
 KEY ix_fsrm_server (server_id,status),
 CONSTRAINT fk_fsrm_subscription FOREIGN KEY (subscription_id) REFERENCES hosting_subscriptions(subscription_id),
 CONSTRAINT fk_fsrm_server FOREIGN KEY (server_id) REFERENCES hosting_servers(server_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
