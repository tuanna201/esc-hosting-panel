ALTER TABLE website_ssl_orders
 ADD COLUMN lease_token CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 ADD COLUMN lease_until_utc DATETIME(6) NULL,
 ADD COLUMN acme_order_url VARCHAR(1024) NULL,
 ADD COLUMN challenge_token VARCHAR(256) CHARACTER SET ascii COLLATE ascii_bin NULL,
 ADD COLUMN key_authorization VARCHAR(1024) CHARACTER SET ascii COLLATE ascii_bin NULL,
 ADD KEY ix_ssl_worker (state,lease_until_utc,created_utc);

-- Do not store certificate private keys in this table. ACME account and
-- certificate keys belong in an external protected secret/key store.
