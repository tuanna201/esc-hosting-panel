-- MariaDB deterministic padding variant; original migration checksum remains authoritative.
ALTER TABLE website_file_operations
 ADD COLUMN leased_site CHAR(36) CHARACTER SET ascii COLLATE ascii_bin GENERATED ALWAYS AS
 (CASE WHEN state='leased' THEN RTRIM(site_id) ELSE NULL END) PERSISTENT,
 ADD UNIQUE KEY ux_file_operation_leased_site (leased_site);
