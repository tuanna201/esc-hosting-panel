CREATE TABLE IF NOT EXISTS website_hosting_settings (
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 document_root VARCHAR(240) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT '.',
 runtime_kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'static',
 runtime_version VARCHAR(32) CHARACTER SET ascii COLLATE ascii_bin NULL,
 cpu_limit_percent SMALLINT UNSIGNED NOT NULL DEFAULT 0,
 private_memory_mb INT UNSIGNED NOT NULL DEFAULT 0,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (site_id),
 CONSTRAINT fk_hosting_settings_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

INSERT INTO website_hosting_settings
 (site_id,document_root,runtime_kind,runtime_version,cpu_limit_percent,private_memory_mb,updated_utc)
SELECT site_id,'.','static',NULL,0,0,UTC_TIMESTAMP(6)
FROM hosting_websites
ON DUPLICATE KEY UPDATE site_id=VALUES(site_id);
