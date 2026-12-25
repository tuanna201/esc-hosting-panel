-- v0.5.1: bounded minute-bucket telemetry history; no change to agent trust.
CREATE TABLE IF NOT EXISTS server_telemetry_history (
 server_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 bucket_utc DATETIME NOT NULL,
 received_utc DATETIME(6) NOT NULL,
 snapshot_json MEDIUMTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
 PRIMARY KEY(server_id,bucket_utc),
 CONSTRAINT fk_telemetry_history_server FOREIGN KEY(server_id) REFERENCES hosting_servers(server_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

-- v0.5.2: placement policy is opt-in; existing servers remain unchanged.
CREATE TABLE IF NOT EXISTS server_placement_policy (
 server_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL PRIMARY KEY,
 group_code VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 maintenance BOOLEAN NOT NULL DEFAULT 1,
 max_sites INT UNSIGNED NOT NULL,
 min_free_disk_bytes BIGINT UNSIGNED NOT NULL,
 max_cpu_percent TINYINT UNSIGNED NOT NULL,
 max_memory_percent TINYINT UNSIGNED NOT NULL,
 updated_utc DATETIME(6) NOT NULL,
 CONSTRAINT fk_placement_server FOREIGN KEY(server_id) REFERENCES hosting_servers(server_id),
 CONSTRAINT ck_placement_limits CHECK(max_sites>0 AND max_cpu_percent BETWEEN 1 AND 100 AND max_memory_percent BETWEEN 1 AND 100)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
