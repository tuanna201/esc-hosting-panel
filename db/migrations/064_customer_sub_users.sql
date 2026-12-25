-- Customer sub-users: extra logins that belong to one owner account (a normal Customer account with no parent).
-- access_level is NULL for owners and every other account; 'readonly' or 'manager' for sub-users (enforced by SubUserPolicy).
ALTER TABLE panel_accounts
 ADD COLUMN parent_account_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 ADD COLUMN access_level VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NULL,
 ADD KEY ix_accounts_parent (parent_account_id);
