-- Early warnings are optional and never affect quota enforcement.
ALTER TABLE hosting_service_plans
 ADD COLUMN disk_warning_percent TINYINT UNSIGNED NOT NULL DEFAULT 0,
 ADD COLUMN bandwidth_warning_percent TINYINT UNSIGNED NOT NULL DEFAULT 0,
 ADD CONSTRAINT ck_plan_disk_warning CHECK (disk_warning_percent <= 100),
 ADD CONSTRAINT ck_plan_bandwidth_warning CHECK (bandwidth_warning_percent <= 100);
