CREATE TABLE IF NOT EXISTS member_product_plan_map (
 product_id VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 plan_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 enabled BOOLEAN NOT NULL DEFAULT 1,
 updated_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (product_id),
 KEY ix_member_product_plan (plan_id),
 CONSTRAINT fk_member_product_plan FOREIGN KEY (plan_id) REFERENCES hosting_service_plans(plan_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS member_sync_events (
 event_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 service_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 tenant_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 product_id VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 request_sha256 BINARY(32) NOT NULL,
 desired_state VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 subscription_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 received_utc DATETIME(6) NOT NULL,
 processed_utc DATETIME(6) NULL,
 outcome VARCHAR(20) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'processing',
 error_code VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 PRIMARY KEY (event_id),
 KEY ix_member_sync_service (service_id,received_utc),
 KEY ix_member_sync_tenant (tenant_id,received_utc),
 CONSTRAINT fk_member_sync_subscription FOREIGN KEY (subscription_id) REFERENCES hosting_subscriptions(subscription_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
