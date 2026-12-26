-- Additional services (add-ons): extra limits and permissions that a subscription can add on top of its hosting plan.
-- Effective limits = plan + sum(add-on extras * quantity), capped to the same maxima as plans; permissions are plan OR any add-on grant.
-- Applied only when the panel runs with ESC_PANEL_ADDONS=1 (default off); the tables are always created.
CREATE TABLE IF NOT EXISTS service_addons (
 addon_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 addon_code VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 display_name VARCHAR(128) NOT NULL,
 enabled BOOLEAN NOT NULL DEFAULT 1,
 extra_websites SMALLINT UNSIGNED NOT NULL DEFAULT 0,
 extra_domains_per_site SMALLINT UNSIGNED NOT NULL DEFAULT 0,
 extra_databases_per_site SMALLINT UNSIGNED NOT NULL DEFAULT 0,
 extra_backup_sets_per_site SMALLINT UNSIGNED NOT NULL DEFAULT 0,
 extra_scheduled_tasks_per_site SMALLINT UNSIGNED NOT NULL DEFAULT 0,
 extra_transfer_accounts_per_site SMALLINT UNSIGNED NOT NULL DEFAULT 0,
 extra_disk_mb INT UNSIGNED NOT NULL DEFAULT 0,
 extra_bandwidth_mb_month INT UNSIGNED NOT NULL DEFAULT 0,
 extra_database_mb INT UNSIGNED NOT NULL DEFAULT 0,
 grant_php BOOLEAN NOT NULL DEFAULT 0,
 grant_aspnet BOOLEAN NOT NULL DEFAULT 0,
 grant_ssl BOOLEAN NOT NULL DEFAULT 0,
 created_utc DATETIME(6) NOT NULL,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (addon_id),
 UNIQUE KEY ux_service_addon_code (addon_code)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS subscription_addons (
 subscription_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 addon_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 quantity TINYINT UNSIGNED NOT NULL DEFAULT 1,
 added_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (subscription_id,addon_id),
 KEY ix_subscription_addon_addon (addon_id),
 CONSTRAINT fk_subscription_addon_sub FOREIGN KEY (subscription_id) REFERENCES hosting_subscriptions(subscription_id) ON DELETE CASCADE,
 CONSTRAINT fk_subscription_addon_addon FOREIGN KEY (addon_id) REFERENCES service_addons(addon_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
