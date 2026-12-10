-- MariaDB deterministic padding variant; original migration checksum remains authoritative.
ALTER TABLE hosting_backup_operations
 ADD COLUMN site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL AFTER backup_id;

UPDATE hosting_backup_operations o
JOIN hosting_backup_sets b ON b.backup_id=o.backup_id
SET o.site_id=b.site_id
WHERE o.site_id IS NULL;

ALTER TABLE hosting_backup_operations
 MODIFY site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 ADD CONSTRAINT fk_backup_operation_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id),
 ADD COLUMN active_restore_site CHAR(36) CHARACTER SET ascii COLLATE ascii_bin GENERATED ALWAYS AS
 (CASE WHEN operation_kind='restore' AND state IN ('queued','leased','needsAttention') THEN RTRIM(site_id) ELSE NULL END) PERSISTENT,
 ADD UNIQUE KEY ux_backup_active_restore_site (active_restore_site);
