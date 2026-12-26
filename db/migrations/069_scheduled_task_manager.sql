-- Scheduled-task manager (Plesk-style page for customers). Adds failure notification settings and the last-run state to
-- the existing website_scheduled_tasks, plus a bounded run history. Run reporting from the Agent and "Run now" are behind
-- ESC_PANEL_TASK_MANAGER (default off); the columns are harmless while it is off.
ALTER TABLE website_scheduled_tasks
 ADD COLUMN IF NOT EXISTS notify_on_failure BOOLEAN NOT NULL DEFAULT 0,
 ADD COLUMN IF NOT EXISTS notify_email VARCHAR(254) CHARACTER SET ascii COLLATE ascii_general_ci NULL,
 ADD COLUMN IF NOT EXISTS last_run_utc DATETIME(6) NULL,
 ADD COLUMN IF NOT EXISTS last_status VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NULL,
 ADD COLUMN IF NOT EXISTS last_exit_code INT NULL,
 ADD COLUMN IF NOT EXISTS run_requested_utc DATETIME(6) NULL,
 ADD COLUMN IF NOT EXISTS notified_run_utc DATETIME(6) NULL;

CREATE TABLE IF NOT EXISTS website_task_runs (
 run_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 task_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 started_utc DATETIME(6) NOT NULL,
 status VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 exit_code INT NULL,
 trigger_kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 PRIMARY KEY (run_id),
 UNIQUE KEY ux_task_run (task_id,started_utc),
 CONSTRAINT fk_task_run_task FOREIGN KEY (task_id) REFERENCES website_scheduled_tasks(task_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
