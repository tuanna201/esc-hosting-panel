-- Subscription data deletion (files, databases, FTP/SFTP accounts, backups, certificates), one lease per website.
-- Nothing here deletes anything by itself: the panel only creates a purge operation when
-- ESC_PANEL_SUBSCRIPTION_DATA_DELETION=1, and the Agent only executes it when ESC_AGENT_SUBSCRIPTION_DATA_DELETION=1.
CREATE TABLE IF NOT EXISTS subscription_purge_operations (
 operation_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 removal_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 step_no SMALLINT UNSIGNED NOT NULL,
 attempt_no TINYINT UNSIGNED NOT NULL,
 subscription_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 state VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'queued',
 lease_token CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 lease_until_utc DATETIME(6) NULL,
 created_utc DATETIME(6) NOT NULL,
 finished_utc DATETIME(6) NULL,
 error_code VARCHAR(80) CHARACTER SET ascii COLLATE ascii_bin NULL,
 report_json TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL,
 PRIMARY KEY (operation_id),
 UNIQUE KEY ux_purge_removal_step_attempt (removal_id,step_no,attempt_no),
 KEY ix_purge_worker (state,created_utc),
 CONSTRAINT fk_purge_removal_step FOREIGN KEY (removal_id,step_no) REFERENCES subscription_removal_steps(removal_id,step_no),
 CONSTRAINT fk_purge_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
