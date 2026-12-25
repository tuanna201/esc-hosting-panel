-- Backup management slice: origin of a backup set, restore ordering behind a safety snapshot,
-- inherited (global) schedules, and the admin-wide default schedule.
-- All new behaviour is off unless ESC_PANEL_BACKUP_MANAGE=1 on the API.
ALTER TABLE hosting_backup_sets
 ADD COLUMN origin VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'manual' AFTER scope_kind;

ALTER TABLE hosting_backup_operations
 ADD COLUMN requires_backup_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL AFTER actor_id;

ALTER TABLE website_backup_schedules
 ADD COLUMN inherited BOOLEAN NOT NULL DEFAULT 0 AFTER enabled;

CREATE TABLE IF NOT EXISTS backup_global_schedule (
 schedule_id TINYINT UNSIGNED NOT NULL,
 updated_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 scope_kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 cadence_kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 day_of_week TINYINT UNSIGNED NULL,
 time_utc TIME NOT NULL,
 retention_days SMALLINT UNSIGNED NOT NULL,
 enabled BOOLEAN NOT NULL DEFAULT 0,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (schedule_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
