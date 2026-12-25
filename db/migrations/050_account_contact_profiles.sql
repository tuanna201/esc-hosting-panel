-- Contact details for customer and reseller accounts (additive; no existing table changes).
-- Admin-only data, one row per account. owner_description is an administrator-only note.
CREATE TABLE IF NOT EXISTS account_contact_profiles (
 account_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 contact_name VARCHAR(200) NOT NULL,
 email VARCHAR(254) NOT NULL,
 company VARCHAR(200) NULL,
 phone VARCHAR(40) NULL,
 address VARCHAR(300) NULL,
 city VARCHAR(100) NULL,
 state_province VARCHAR(100) NULL,
 postal_code VARCHAR(20) NULL,
 country CHAR(2) CHARACTER SET ascii COLLATE ascii_bin NULL,
 extra_info VARCHAR(2000) NULL,
 owner_description VARCHAR(2000) NULL,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (account_id),
 CONSTRAINT fk_contact_profile_account FOREIGN KEY (account_id) REFERENCES panel_accounts(account_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
