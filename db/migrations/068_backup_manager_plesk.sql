-- Plesk-style Backup Manager slice: restore only some components of a backup, and "keep the newest N scheduled backups".
-- Both are inert unless ESC_PANEL_BACKUP_MANAGE=1 on the API (the same switch as migration 057).
ALTER TABLE hosting_backup_operations
 ADD COLUMN restore_components VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NULL AFTER requires_backup_id;

ALTER TABLE website_backup_schedules
 ADD COLUMN keep_count SMALLINT UNSIGNED NULL AFTER retention_days;
