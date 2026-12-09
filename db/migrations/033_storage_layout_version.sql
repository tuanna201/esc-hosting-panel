ALTER TABLE hosting_websites
 ADD COLUMN storage_layout_version TINYINT UNSIGNED NOT NULL DEFAULT 1 AFTER subscription_id,
 ADD KEY ix_hosting_websites_layout (storage_layout_version);
