-- Non-destructive retention and two-person purge authorization.
-- Purge remains fail-closed until a separately reviewed agent executor is implemented.
CREATE TABLE IF NOT EXISTS website_retention (
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 state VARCHAR(24) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 retain_until_utc DATETIME(6) NOT NULL,
 purge_requested_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 purge_requested_utc DATETIME(6) NULL,
 purge_approved_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 purge_approved_utc DATETIME(6) NULL,
 reactivation_requested_by CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 reactivation_requested_utc DATETIME(6) NULL,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (site_id),
 KEY ix_retention_state_due (state,retain_until_utc),
 CONSTRAINT fk_retention_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

-- Existing verified deprovisions are retained too. Do not interpret expiry as permission to delete.
INSERT INTO website_retention(site_id,state,retain_until_utc,updated_utc)
SELECT site_id,'retained',DATE_ADD(deprovisioned_utc,INTERVAL 30 DAY),UTC_TIMESTAMP(6)
FROM hosting_websites WHERE deprovisioned_utc IS NOT NULL
ON DUPLICATE KEY UPDATE site_id=VALUES(site_id);
