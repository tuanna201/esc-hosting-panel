CREATE TABLE IF NOT EXISTS server_runtime_catalog (
 server_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 runtime_kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 runtime_version VARCHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT '',
 enabled BOOLEAN NOT NULL DEFAULT 1,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (server_id,runtime_kind,runtime_version),
 CONSTRAINT fk_runtime_server FOREIGN KEY (server_id) REFERENCES hosting_servers(server_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
