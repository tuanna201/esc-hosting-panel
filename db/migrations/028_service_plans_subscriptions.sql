CREATE TABLE IF NOT EXISTS hosting_service_plans (
 plan_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 plan_code VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 display_name VARCHAR(128) NOT NULL,
 enabled BOOLEAN NOT NULL DEFAULT 1,
 max_websites SMALLINT UNSIGNED NOT NULL,
 max_domains_per_site SMALLINT UNSIGNED NOT NULL,
 max_databases_per_site SMALLINT UNSIGNED NOT NULL,
 max_backup_sets_per_site SMALLINT UNSIGNED NOT NULL,
 max_scheduled_tasks_per_site SMALLINT UNSIGNED NOT NULL,
 max_transfer_accounts_per_site SMALLINT UNSIGNED NOT NULL,
 disk_quota_mb INT UNSIGNED NOT NULL,
 bandwidth_quota_mb_month INT UNSIGNED NOT NULL,
 database_quota_mb INT UNSIGNED NOT NULL,
 backup_retention_days SMALLINT UNSIGNED NOT NULL,
 cpu_limit_percent TINYINT UNSIGNED NOT NULL,
 private_memory_mb INT UNSIGNED NOT NULL,
 allow_php BOOLEAN NOT NULL DEFAULT 1,
 allow_aspnet BOOLEAN NOT NULL DEFAULT 1,
 allow_ssl BOOLEAN NOT NULL DEFAULT 1,
 created_utc DATETIME(6) NOT NULL,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (plan_id),
 UNIQUE KEY ux_service_plan_code (plan_code)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS hosting_subscriptions (
 subscription_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 tenant_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 plan_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 display_name VARCHAR(128) NOT NULL,
 status VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'active',
 external_source VARCHAR(32) CHARACTER SET ascii COLLATE ascii_bin NULL,
 external_service_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NULL,
 starts_utc DATETIME(6) NOT NULL,
 ends_utc DATETIME(6) NULL,
 created_utc DATETIME(6) NOT NULL,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (subscription_id),
 UNIQUE KEY ux_subscription_external (external_source,external_service_id),
 KEY ix_subscription_tenant (tenant_id,status),
 CONSTRAINT fk_subscription_tenant FOREIGN KEY (tenant_id) REFERENCES panel_tenants(tenant_id),
 CONSTRAINT fk_subscription_plan FOREIGN KEY (plan_id) REFERENCES hosting_service_plans(plan_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

ALTER TABLE hosting_websites
 ADD COLUMN subscription_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL AFTER tenant_id,
 ADD KEY ix_hosting_websites_subscription (subscription_id),
 ADD CONSTRAINT fk_hosting_website_subscription FOREIGN KEY (subscription_id) REFERENCES hosting_subscriptions(subscription_id);

ALTER TABLE provisioning_jobs
 ADD COLUMN subscription_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL AFTER tenant_id,
 ADD KEY ix_provisioning_job_subscription (subscription_id),
 ADD CONSTRAINT fk_provisioning_job_subscription FOREIGN KEY (subscription_id) REFERENCES hosting_subscriptions(subscription_id);

CREATE TABLE IF NOT EXISTS website_resource_usage (
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 disk_bytes BIGINT UNSIGNED NOT NULL DEFAULT 0,
 bandwidth_month_bytes BIGINT UNSIGNED NOT NULL DEFAULT 0,
 bandwidth_month CHAR(7) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT '',
 measured_utc DATETIME(6) NULL,
 PRIMARY KEY (site_id),
 CONSTRAINT fk_website_usage_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
