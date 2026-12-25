-- Short-lived, application-encrypted holder for a customer-uploaded certificate (normalized PFX + its random password).
-- Never plaintext. The row is deleted when the Agent claims the order, when the order is cancelled/expires, or by the purge.
CREATE TABLE IF NOT EXISTS ssl_upload_secrets (
 order_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 key_version SMALLINT UNSIGNED NOT NULL,
 sealed_secret MEDIUMBLOB NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (order_id),
 KEY ix_ssl_upload_secret_age (created_utc),
 CONSTRAINT fk_ssl_upload_secret_order FOREIGN KEY (order_id) REFERENCES website_ssl_orders(order_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
