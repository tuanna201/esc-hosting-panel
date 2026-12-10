-- MariaDB deterministic padding variant; original migration checksum remains authoritative.
CREATE TABLE IF NOT EXISTS server_database_catalog (
 server_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 engine VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 engine_version VARCHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT '',
 enabled BOOLEAN NOT NULL DEFAULT 1,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (server_id,engine),
 CONSTRAINT fk_database_engine_server FOREIGN KEY (server_id) REFERENCES hosting_servers(server_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS website_databases (
 database_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 server_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 engine VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 database_name VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 login_name VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 quota_mb INT UNSIGNED NOT NULL,
 state VARCHAR(20) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'queued',
 created_utc DATETIME(6) NOT NULL,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (database_id),
 UNIQUE KEY ux_website_database_name (server_id,engine,database_name),
 UNIQUE KEY ux_website_database_login (server_id,engine,login_name),
 KEY ix_website_databases_site (site_id,created_utc),
 CONSTRAINT fk_website_database_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id),
 CONSTRAINT fk_website_database_server FOREIGN KEY (server_id) REFERENCES hosting_servers(server_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS database_operations (
 operation_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 database_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 actor_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 operation_kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 state VARCHAR(20) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'queued',
 created_utc DATETIME(6) NOT NULL,
 lease_token CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 lease_until_utc DATETIME(6) NULL,
 finished_utc DATETIME(6) NULL,
 error_code VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 active_database CHAR(36) CHARACTER SET ascii COLLATE ascii_bin GENERATED ALWAYS AS
 (CASE WHEN state IN ('queued','leased','needsAttention') THEN RTRIM(database_id) ELSE NULL END) PERSISTENT,
 PRIMARY KEY (operation_id),
 UNIQUE KEY ux_database_active_operation (active_database),
 KEY ix_database_worker (state,lease_until_utc,created_utc),
 CONSTRAINT fk_database_operation_database FOREIGN KEY (database_id) REFERENCES website_databases(database_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS database_one_time_secrets (
 database_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 encrypted_secret VARBINARY(192) NOT NULL,
 key_version SMALLINT UNSIGNED NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 expires_utc DATETIME(6) NOT NULL,
 consumed_utc DATETIME(6) NULL,
 PRIMARY KEY (database_id),
 CONSTRAINT fk_database_secret_database FOREIGN KEY (database_id) REFERENCES website_databases(database_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
