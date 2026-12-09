-- Dedicated test database only, after 003_accounts.sql.
CREATE TABLE IF NOT EXISTS account_tenants (
 account_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 tenant_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 PRIMARY KEY (account_id, tenant_id),
 CONSTRAINT fk_account_tenants_account FOREIGN KEY (account_id) REFERENCES panel_accounts(account_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
