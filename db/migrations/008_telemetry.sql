-- Fresh disposable test database only.
CREATE TABLE IF NOT EXISTS server_telemetry (
 server_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 received_utc DATETIME(6) NOT NULL,
 snapshot_json MEDIUMTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
 PRIMARY KEY (server_id),
 CONSTRAINT fk_telemetry_server FOREIGN KEY (server_id) REFERENCES hosting_servers(server_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
