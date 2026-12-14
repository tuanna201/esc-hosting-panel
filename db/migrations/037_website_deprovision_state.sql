ALTER TABLE hosting_websites
 ADD COLUMN deprovisioned_utc DATETIME(6) NULL AFTER created_utc,
 ADD KEY ix_website_deprovisioned (tenant_id,deprovisioned_utc);
