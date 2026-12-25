-- Dedicated test database only, after 003_accounts.sql and 004_memberships.sql.
CREATE TABLE IF NOT EXISTS customers (
 tenant_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 account_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 contact_name VARCHAR(128) NOT NULL,
 email VARCHAR(254) NOT NULL,
 status VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'Active',
 created_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (tenant_id),
 UNIQUE KEY ux_customers_account (account_id),
 CONSTRAINT fk_customers_account FOREIGN KEY (account_id) REFERENCES panel_accounts(account_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
