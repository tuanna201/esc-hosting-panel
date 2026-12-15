CREATE TABLE website_firewall_rules (
 rule_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL PRIMARY KEY,
 server_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 local_ip VARCHAR(45) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 remote_network VARCHAR(49) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 requested_action ENUM('enable','disable','remove') NOT NULL,
 applied_action ENUM('enable','disable','remove') NULL,
 operation_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 state ENUM('queued','leased','applied','failed') NOT NULL,
 lease_token CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 lease_until_utc DATETIME(6) NULL,
 updated_utc DATETIME(6) NOT NULL,
 KEY ix_firewall_server_queue (server_id,state,updated_utc,rule_id),
 CONSTRAINT fk_firewall_rule_server FOREIGN KEY (server_id) REFERENCES hosting_servers(server_id)
) ENGINE=InnoDB;
