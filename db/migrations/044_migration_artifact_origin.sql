-- A migration clone references source artifacts; it does not own their physical bytes.
ALTER TABLE hosting_backup_sets
 ADD COLUMN artifact_site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 ADD COLUMN artifact_backup_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 ADD CONSTRAINT fk_backup_artifact_site FOREIGN KEY(artifact_site_id) REFERENCES hosting_websites(site_id),
 ADD CONSTRAINT fk_backup_artifact_backup FOREIGN KEY(artifact_backup_id) REFERENCES hosting_backup_sets(backup_id);
-- Recover provenance of already-created migration clones without rewriting old migrations.
UPDATE hosting_backup_sets b JOIN hosting_migrations m ON m.restore_backup_id=b.backup_id
SET b.artifact_site_id=m.source_site_id,b.artifact_backup_id=m.source_backup_id;
ALTER TABLE hosting_migrations
 ADD COLUMN verified_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 ADD COLUMN verified_utc DATETIME(6) NULL,
 ADD COLUMN verification_note VARCHAR(1000) NULL,
 ADD COLUMN rollback_operation_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 ADD CONSTRAINT fk_migration_rollback_operation FOREIGN KEY(rollback_operation_id) REFERENCES website_operations(operation_id);
