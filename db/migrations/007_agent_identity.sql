-- Experimental local mTLS enrollment. Apply once to a fresh test database.
ALTER TABLE hosting_servers ADD COLUMN agent_cert_sha256 CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 ADD UNIQUE KEY ux_server_agent_certificate (agent_cert_sha256);
