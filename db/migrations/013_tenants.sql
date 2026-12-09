-- Preserve existing tenant identifiers from the alpha schema.
CREATE TABLE IF NOT EXISTS panel_tenants (
 tenant_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 display_name VARCHAR(200) NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (tenant_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
INSERT INTO panel_tenants (tenant_id,display_name,created_utc)
 SELECT tenant_id,tenant_id,UTC_TIMESTAMP(6)
 FROM (SELECT tenant_id FROM account_tenants UNION SELECT tenant_id FROM tenant_servers UNION SELECT tenant_id FROM provisioning_jobs) AS existing_tenants;
