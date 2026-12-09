-- New test database only. No automatic server enrollment is implemented.
CREATE TABLE IF NOT EXISTS hosting_servers (
 server_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 platform VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 enabled BOOLEAN NOT NULL DEFAULT 1,
 PRIMARY KEY (server_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
CREATE TABLE IF NOT EXISTS tenant_servers (
 tenant_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 server_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 PRIMARY KEY (tenant_id, server_id),
 CONSTRAINT fk_tenant_servers_server FOREIGN KEY (server_id) REFERENCES hosting_servers(server_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
