-- Upgrade already-applied schemas without rewriting their original migration hashes.
-- RTRIM makes CASE results independent of PAD_CHAR_TO_FULL_LENGTH.
ALTER TABLE website_operations MODIFY active_site CHAR(36) CHARACTER SET ascii COLLATE ascii_bin GENERATED ALWAYS AS (CASE WHEN state IN ('queued','leased','needsAttention') THEN RTRIM(site_id) ELSE NULL END) PERSISTENT;
ALTER TABLE website_file_operations MODIFY leased_site CHAR(36) CHARACTER SET ascii COLLATE ascii_bin GENERATED ALWAYS AS (CASE WHEN state='leased' THEN RTRIM(site_id) ELSE NULL END) PERSISTENT;
ALTER TABLE database_operations MODIFY active_database CHAR(36) CHARACTER SET ascii COLLATE ascii_bin GENERATED ALWAYS AS (CASE WHEN state IN ('queued','leased','needsAttention') THEN RTRIM(database_id) ELSE NULL END) PERSISTENT;
ALTER TABLE hosting_backup_operations MODIFY active_backup CHAR(36) CHARACTER SET ascii COLLATE ascii_bin GENERATED ALWAYS AS (CASE WHEN state IN ('queued','leased','needsAttention') THEN RTRIM(backup_id) ELSE NULL END) PERSISTENT,
 MODIFY active_restore_site CHAR(36) CHARACTER SET ascii COLLATE ascii_bin GENERATED ALWAYS AS (CASE WHEN operation_kind='restore' AND state IN ('queued','leased','needsAttention') THEN RTRIM(site_id) ELSE NULL END) PERSISTENT;
ALTER TABLE website_github_deploy_jobs MODIFY active_site CHAR(36) CHARACTER SET ascii COLLATE ascii_bin GENERATED ALWAYS AS (CASE WHEN state IN ('queued','leased','needsAttention') THEN RTRIM(site_id) ELSE NULL END) PERSISTENT;
ALTER TABLE website_retention_executions MODIFY active_site CHAR(36) CHARACTER SET ascii COLLATE ascii_bin GENERATED ALWAYS AS (CASE WHEN state IN ('preflight','staged','executing','needsAttention') THEN RTRIM(site_id) ELSE NULL END) PERSISTENT;
ALTER TABLE website_retention_verifications MODIFY active_site CHAR(36) CHARACTER SET ascii COLLATE ascii_bin GENERATED ALWAYS AS (CASE WHEN state IN ('queued','leased','needsAttention') THEN RTRIM(site_id) ELSE NULL END) PERSISTENT;
