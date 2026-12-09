CREATE TABLE IF NOT EXISTS website_ssl_policies (
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 mode VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'off',
 provider VARCHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'acme-http01',
 renew_before_days SMALLINT UNSIGNED NOT NULL DEFAULT 30,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (site_id),
 CONSTRAINT fk_ssl_policy_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS website_ssl_orders (
 order_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 hostname VARCHAR(253) CHARACTER SET ascii COLLATE ascii_general_ci NOT NULL,
 provider VARCHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 state VARCHAR(24) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 updated_utc DATETIME(6) NOT NULL,
 not_after_utc DATETIME(6) NULL,
 certificate_sha256 CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 last_error_code VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 active_hostname VARCHAR(253) CHARACTER SET ascii COLLATE ascii_general_ci GENERATED ALWAYS AS
  (CASE WHEN state IN ('queued','validating','finalizing','installing') THEN hostname ELSE NULL END) PERSISTENT,
 PRIMARY KEY (order_id),
 UNIQUE KEY ux_ssl_active_hostname (active_hostname),
 KEY ix_ssl_site_history (site_id,created_utc),
 KEY ix_ssl_renewal (state,not_after_utc),
 CONSTRAINT fk_ssl_order_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

INSERT INTO website_ssl_policies (site_id,mode,provider,renew_before_days,updated_utc)
SELECT site_id,'off','acme-http01',30,UTC_TIMESTAMP(6)
FROM hosting_websites
ON DUPLICATE KEY UPDATE site_id=VALUES(site_id);
