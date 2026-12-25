-- A reseller account may be assigned one shared hosting service plan (shown as the reseller's plan and used as the
-- default when creating its customers). The plan is shared; no per-reseller price list. Nothing is enforced by this table.
CREATE TABLE IF NOT EXISTS reseller_plan_assignments (
 account_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 plan_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 assigned_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (account_id),
 KEY ix_reseller_plan_assignments_plan (plan_id),
 CONSTRAINT fk_reseller_plan_account FOREIGN KEY (account_id) REFERENCES panel_accounts(account_id),
 CONSTRAINT fk_reseller_plan_plan FOREIGN KEY (plan_id) REFERENCES hosting_service_plans(plan_id)
) ENGINE=InnoDB DEFAULT CHARSET=ascii COLLATE=ascii_bin;
