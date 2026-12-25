-- Plesk import ledger (additive; no existing table is changed). Every object an import run creates is recorded in
-- plesk_import_items so a run can be rolled back by deleting only what that run created.
CREATE TABLE IF NOT EXISTS plesk_import_runs (
 run_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 actor_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 source_host VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 status VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 created_count INT UNSIGNED NOT NULL DEFAULT 0,
 skipped_count INT UNSIGNED NOT NULL DEFAULT 0,
 started_utc DATETIME(6) NOT NULL,
 rolled_back_utc DATETIME(6) NULL,
 PRIMARY KEY (run_id)
) ENGINE=InnoDB DEFAULT CHARSET=ascii COLLATE=ascii_bin;

CREATE TABLE IF NOT EXISTS plesk_import_items (
 run_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 kind VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 plesk_ref VARCHAR(300) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 panel_ref VARCHAR(200) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 outcome VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (run_id, kind, plesk_ref),
 KEY ix_plesk_items_ref (kind, plesk_ref),
 CONSTRAINT fk_plesk_items_run FOREIGN KEY (run_id) REFERENCES plesk_import_runs(run_id)
) ENGINE=InnoDB DEFAULT CHARSET=ascii COLLATE=ascii_bin;
