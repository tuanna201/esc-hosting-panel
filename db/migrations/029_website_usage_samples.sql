CREATE TABLE IF NOT EXISTS website_usage_samples (
 sample_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 disk_bytes BIGINT UNSIGNED NOT NULL,
 bandwidth_month_bytes BIGINT UNSIGNED NOT NULL,
 bandwidth_month CHAR(7) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 measured_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (sample_id),
 KEY ix_usage_samples_site_time (site_id,measured_utc),
 CONSTRAINT fk_usage_sample_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
