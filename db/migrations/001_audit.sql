-- Run manually only against a new, dedicated test database.
-- Application credentials should receive INSERT/SELECT but not UPDATE/DELETE on audit_events.
CREATE TABLE IF NOT EXISTS audit_events (
  event_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  occurred_utc DATETIME(6) NOT NULL,
  actor_id VARCHAR(128) NOT NULL,
  action_name VARCHAR(96) NOT NULL,
  target_id VARCHAR(128) NULL,
  outcome VARCHAR(16) NOT NULL,
  correlation_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  PRIMARY KEY (event_id),
  KEY ix_audit_occurred (occurred_utc),
  KEY ix_audit_actor_time (actor_id, occurred_utc)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
