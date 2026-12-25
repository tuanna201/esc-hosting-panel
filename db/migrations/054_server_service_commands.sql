-- Admin-requested start/stop/restart of an allow-listed Windows service (see Esc.Panel.Core.ServerServiceCatalog).
-- The API only queues a row; the Agent on that server claims it under a lease and reports the resulting state.
-- Disabled unless ESC_PANEL_SERVICE_CONTROL=1 on the API and ESC_AGENT_SERVICE_CONTROL=1 on the Agent.
CREATE TABLE IF NOT EXISTS server_service_commands (
 command_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 server_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 service_name VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 action_name VARCHAR(8) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 requested_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 reason VARCHAR(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL,
 state VARCHAR(12) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'queued',
 lease_token CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 lease_until_utc DATETIME(6) NULL,
 result_state VARCHAR(24) CHARACTER SET ascii COLLATE ascii_bin NULL,
 error_code VARCHAR(80) CHARACTER SET ascii COLLATE ascii_bin NULL,
 created_utc DATETIME(6) NOT NULL,
 finished_utc DATETIME(6) NULL,
 PRIMARY KEY (command_id),
 KEY ix_service_commands_server (server_id,state,created_utc),
 CONSTRAINT fk_service_command_server FOREIGN KEY (server_id) REFERENCES hosting_servers(server_id)
) ENGINE=InnoDB DEFAULT CHARSET=ascii COLLATE=ascii_bin;
