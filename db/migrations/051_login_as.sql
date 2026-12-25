-- "Log in as customer/reseller": an impersonation session is a normal panel_sessions row of the TARGET account
-- (so tenant isolation is exactly the target's), marked with the administrator and the administrator's own
-- session. It is valid only while that administrator session is valid, so signing out revokes it.
ALTER TABLE panel_sessions
 ADD COLUMN impersonator_account_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 ADD COLUMN impersonator_session_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 ADD KEY ix_sessions_impersonator (impersonator_session_id, revoked_utc);
