-- Paced subscription removal. The panel suspends the subscription, then removes each website's IIS site/pool through
-- the existing removeIis operation, one subscription and one step at a time. Irreversible data-purge steps are recorded
-- here but stay 'blocked' until an agent purge executor is enabled (see docs/subscription-removal.md).
ALTER TABLE hosting_subscriptions
 ADD COLUMN removal_state VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NULL,
 ADD COLUMN removed_utc DATETIME(6) NULL;

CREATE TABLE IF NOT EXISTS subscription_removals (
 removal_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 subscription_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 requested_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 state VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'queued',
 not_before_utc DATETIME(6) NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 updated_utc DATETIME(6) NOT NULL,
 finished_utc DATETIME(6) NULL,
 error_code VARCHAR(80) CHARACTER SET ascii COLLATE ascii_bin NULL,
 active_subscription CHAR(36) CHARACTER SET ascii COLLATE ascii_bin
 GENERATED ALWAYS AS (CASE WHEN state IN ('queued','running','waitingData','needsAttention') THEN subscription_id ELSE NULL END) PERSISTENT,
 PRIMARY KEY (removal_id),
 UNIQUE KEY ux_subscription_removal_active (active_subscription),
 KEY ix_subscription_removal_due (state,not_before_utc),
 CONSTRAINT fk_removal_subscription FOREIGN KEY (subscription_id) REFERENCES hosting_subscriptions(subscription_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS subscription_removal_steps (
 removal_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 step_no SMALLINT UNSIGNED NOT NULL,
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 step_kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 state VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'pending',
 operation_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 attempts TINYINT UNSIGNED NOT NULL DEFAULT 0,
 not_before_utc DATETIME(6) NOT NULL,
 started_utc DATETIME(6) NULL,
 finished_utc DATETIME(6) NULL,
 error_code VARCHAR(80) CHARACTER SET ascii COLLATE ascii_bin NULL,
 PRIMARY KEY (removal_id,step_no),
 CONSTRAINT fk_removal_step_removal FOREIGN KEY (removal_id) REFERENCES subscription_removals(removal_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
