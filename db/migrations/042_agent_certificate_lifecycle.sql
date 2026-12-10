-- Public metadata only. Private keys never enter the control-plane database.
ALTER TABLE hosting_servers ADD COLUMN agent_cert_not_after_utc DATETIME(6) NULL;
CREATE TABLE IF NOT EXISTS revoked_agent_certificates (
 certificate_sha256 CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL PRIMARY KEY,
 server_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 revoked_utc DATETIME(6) NOT NULL,
 revoked_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 CONSTRAINT fk_revoked_agent_server FOREIGN KEY(server_id) REFERENCES hosting_servers(server_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
