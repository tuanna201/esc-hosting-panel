CREATE TABLE IF NOT EXISTS partner_api_clients (
 client_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 tenant_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 client_name VARCHAR(128) NOT NULL,
 key_prefix VARCHAR(20) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 key_sha256 BINARY(32) NOT NULL,
 enabled BOOLEAN NOT NULL DEFAULT 1,
 created_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 expires_utc DATETIME(6) NULL,
 last_used_utc DATETIME(6) NULL,
 PRIMARY KEY (client_id),
 UNIQUE KEY ux_partner_key_sha (key_sha256),
 KEY ix_partner_tenant (tenant_id,enabled),
 KEY ix_partner_prefix (key_prefix),
 CONSTRAINT fk_partner_tenant FOREIGN KEY (tenant_id) REFERENCES panel_tenants(tenant_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS partner_api_scopes (
 client_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 scope_name VARCHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 PRIMARY KEY (client_id,scope_name),
 CONSTRAINT fk_partner_scope_client FOREIGN KEY (client_id) REFERENCES partner_api_clients(client_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
