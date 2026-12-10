-- MariaDB deterministic padding variant; original migration checksum remains authoritative.
ALTER TABLE website_github_deploy_jobs
 ADD COLUMN active_site CHAR(36) CHARACTER SET ascii COLLATE ascii_bin GENERATED ALWAYS AS
 (CASE WHEN state IN ('queued','leased','needsAttention') THEN RTRIM(site_id) ELSE NULL END) PERSISTENT,
 ADD UNIQUE KEY ux_github_deploy_active_site (active_site);
