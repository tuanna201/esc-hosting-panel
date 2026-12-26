-- Database users per website (Plesk "Database users"). Additive: the login created together with a database
-- (website_databases.login_name) keeps working and is not touched. These users are separate, may be granted
-- access to several databases of the same website and engine, and are managed through queued Agent operations.
CREATE TABLE IF NOT EXISTS website_database_users (
 user_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 server_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 engine VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 label VARCHAR(32) CHARACTER SET ascii COLLATE ascii_general_ci NOT NULL,
 login_name VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 state VARCHAR(20) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'queued',
 password_issued_utc DATETIME(6) NULL,
 last_error VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 created_utc DATETIME(6) NOT NULL,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (user_id),
 UNIQUE KEY ux_database_user_label (site_id,label),
 UNIQUE KEY ux_database_user_login (server_id,engine,login_name),
 CONSTRAINT fk_database_user_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id),
 CONSTRAINT fk_database_user_server FOREIGN KEY (server_id) REFERENCES hosting_servers(server_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS website_database_user_grants (
 user_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 database_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 access VARCHAR(8) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 PRIMARY KEY (user_id,database_id),
 KEY ix_database_user_grants_db (database_id),
 CONSTRAINT fk_grant_user FOREIGN KEY (user_id) REFERENCES website_database_users(user_id) ON DELETE CASCADE,
 CONSTRAINT fk_grant_database FOREIGN KEY (database_id) REFERENCES website_databases(database_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS database_user_operations (
 operation_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 user_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 actor_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 operation_kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 state VARCHAR(20) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'queued',
 created_utc DATETIME(6) NOT NULL,
 lease_token CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 lease_until_utc DATETIME(6) NULL,
 finished_utc DATETIME(6) NULL,
 error_code VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 active_user CHAR(36) CHARACTER SET ascii COLLATE ascii_bin GENERATED ALWAYS AS
 (CASE WHEN state IN ('queued','leased') THEN RTRIM(user_id) ELSE NULL END) PERSISTENT,
 PRIMARY KEY (operation_id),
 UNIQUE KEY ux_database_user_active_operation (active_user),
 KEY ix_database_user_worker (state,lease_until_utc,created_utc),
 CONSTRAINT fk_database_user_operation_user FOREIGN KEY (user_id) REFERENCES website_database_users(user_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS database_user_secrets (
 user_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 encrypted_secret VARBINARY(192) NOT NULL,
 key_version SMALLINT UNSIGNED NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 expires_utc DATETIME(6) NOT NULL,
 consumed_utc DATETIME(6) NULL,
 PRIMARY KEY (user_id),
 CONSTRAINT fk_database_user_secret_user FOREIGN KEY (user_id) REFERENCES website_database_users(user_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
