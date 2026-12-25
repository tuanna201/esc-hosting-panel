-- Reseller removal (docs/reseller-removal.md). A request disables the reseller and the login accounts of the customers
-- that go with it, then fans out into the existing paced subscription removal (one removal per subscription, no backup,
-- slow scheduled deletion). When every subscription removal has been handed over and finished (or is only waiting for
-- data deletion, which stays OFF by default) the reseller and customer login accounts are deleted in one transaction.
-- Tenants and subscription rows are kept as history; the panel accounts hold no foreign keys here so they can be deleted.
CREATE TABLE IF NOT EXISTS reseller_removals (
 removal_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 reseller_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 reseller_username VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 reseller_was_enabled BOOLEAN NOT NULL DEFAULT 1,
 requested_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 state VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'queued',
 not_before_utc DATETIME(6) NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 updated_utc DATETIME(6) NOT NULL,
 finished_utc DATETIME(6) NULL,
 error_code VARCHAR(80) CHARACTER SET ascii COLLATE ascii_bin NULL,
 data_pending INT UNSIGNED NOT NULL DEFAULT 0,
 is_active TINYINT NULL DEFAULT 1,
 PRIMARY KEY (removal_id),
 UNIQUE KEY ux_reseller_removal_active (reseller_id,is_active),
 KEY ix_reseller_removal_due (state,not_before_utc)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

-- kind: subscription (ref = subscription id), tenant (removed with the reseller), skipTenant (shared with another reseller or
-- administrator: only this reseller's link is dropped), account (customer login deleted at the end), accountUnlink (customer
-- login that also belongs to a kept tenant: only the removed tenants' links are dropped).
CREATE TABLE IF NOT EXISTS reseller_removal_items (
 removal_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 item_no INT UNSIGNED NOT NULL,
 kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 ref_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 tenant_id VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NULL,
 state VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'pending',
 was_enabled BOOLEAN NULL,
 subscription_removal_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 attempts SMALLINT UNSIGNED NOT NULL DEFAULT 0,
 not_before_utc DATETIME(6) NOT NULL,
 error_code VARCHAR(80) CHARACTER SET ascii COLLATE ascii_bin NULL,
 PRIMARY KEY (removal_id,item_no),
 KEY ix_reseller_removal_item_ref (kind,ref_id),
 CONSTRAINT fk_reseller_removal_item FOREIGN KEY (removal_id) REFERENCES reseller_removals(removal_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
