-- One notice per certificate and threshold (30, 14, 7, 1 days left; 0 = expired). The unique key is what prevents repeated notices.
CREATE TABLE IF NOT EXISTS ssl_expiry_notices (
 notice_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 hostname VARCHAR(253) CHARACTER SET ascii COLLATE ascii_general_ci NOT NULL,
 not_after_utc DATETIME(6) NOT NULL,
 threshold_days SMALLINT UNSIGNED NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 acknowledged_utc DATETIME(6) NULL,
 acknowledged_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 PRIMARY KEY (notice_id),
 UNIQUE KEY ux_ssl_notice_once (site_id,not_after_utc,threshold_days),
 KEY ix_ssl_notice_open (acknowledged_utc,created_utc),
 CONSTRAINT fk_ssl_notice_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
