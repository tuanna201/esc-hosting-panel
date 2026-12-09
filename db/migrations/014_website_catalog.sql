-- v0.3: desired website inventory, not proof of live IIS resources.
-- Legacy jobs are deliberately not imported as verified websites.
CREATE TABLE IF NOT EXISTS hosting_websites (
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 tenant_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 server_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 site_name VARCHAR(63) CHARACTER SET ascii COLLATE ascii_general_ci NOT NULL,
 create_job_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (site_id),
 UNIQUE KEY ux_website_job (create_job_id),
 UNIQUE KEY ux_website_name (tenant_id,site_name),
 CONSTRAINT fk_website_tenant FOREIGN KEY (tenant_id) REFERENCES panel_tenants(tenant_id),
 CONSTRAINT fk_website_server FOREIGN KEY (server_id) REFERENCES hosting_servers(server_id),
 CONSTRAINT fk_website_create_job FOREIGN KEY (create_job_id) REFERENCES provisioning_jobs(job_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS hosting_domains (
 domain_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 hostname VARCHAR(253) CHARACTER SET ascii COLLATE ascii_general_ci NOT NULL,
 domain_kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (domain_id),
 UNIQUE KEY ux_hosting_hostname (hostname),
 KEY ix_domain_site (site_id),
 CONSTRAINT fk_domain_website FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
