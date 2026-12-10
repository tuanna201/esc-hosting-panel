CREATE TABLE IF NOT EXISTS server_alerts (
 alert_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL PRIMARY KEY,
 server_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 reason_codes VARCHAR(512) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 opened_utc DATETIME(6) NOT NULL,
 updated_utc DATETIME(6) NOT NULL,
 resolved_utc DATETIME(6) NULL,
 acknowledged_utc DATETIME(6) NULL,
 acknowledged_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 active_server VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin GENERATED ALWAYS AS
 (CASE WHEN resolved_utc IS NULL THEN server_id ELSE NULL END) PERSISTENT,
 UNIQUE KEY ux_active_server_alert(active_server),
 KEY ix_server_alert_history(opened_utc),
 CONSTRAINT fk_alert_server FOREIGN KEY(server_id) REFERENCES hosting_servers(server_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
CREATE TABLE IF NOT EXISTS alert_email_outbox (
 alert_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL PRIMARY KEY,
 state VARCHAR(24) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'pending',
 created_utc DATETIME(6) NOT NULL,
 lease_token CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 lease_until_utc DATETIME(6) NULL,
 sent_utc DATETIME(6) NULL,
 error_code VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 CONSTRAINT fk_alert_email FOREIGN KEY(alert_id) REFERENCES server_alerts(alert_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
