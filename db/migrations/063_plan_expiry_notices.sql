-- One notice per subscription end date and threshold (30, 14, 7, 1 days left; 0 = ended). The unique key prevents repeats.
CREATE TABLE IF NOT EXISTS plan_expiry_notices (
 notice_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 subscription_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 ends_utc DATETIME(6) NOT NULL,
 threshold_days SMALLINT UNSIGNED NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 acknowledged_utc DATETIME(6) NULL,
 acknowledged_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 PRIMARY KEY (notice_id),
 UNIQUE KEY ux_plan_notice_once (subscription_id,ends_utc,threshold_days),
 KEY ix_plan_notice_open (acknowledged_utc,created_utc),
 CONSTRAINT fk_plan_notice_subscription FOREIGN KEY (subscription_id) REFERENCES hosting_subscriptions(subscription_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
