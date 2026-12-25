-- Reseller plans ("Gói dịch vụ đại lý"): limits and permissions for a reseller account as a whole, separate from the
-- hosting plans that size one subscription. A NULL limit means unlimited. overuse_policy 'block' refuses new items once a
-- limit is reached; 'notify' lets them through and the reseller page shows the overuse. Admin-managed only.
CREATE TABLE IF NOT EXISTS reseller_plans (
 plan_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 plan_code VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 display_name VARCHAR(128) NOT NULL,
 enabled BOOLEAN NOT NULL DEFAULT 1,
 max_customers INT UNSIGNED NULL,
 max_subscriptions INT UNSIGNED NULL,
 max_websites INT UNSIGNED NULL,
 max_domains INT UNSIGNED NULL,
 max_databases INT UNSIGNED NULL,
 max_transfer_accounts INT UNSIGNED NULL,
 disk_quota_mb BIGINT UNSIGNED NULL,
 bandwidth_quota_mb_month BIGINT UNSIGNED NULL,
 overuse_policy VARCHAR(8) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'block',
 allow_create_websites BOOLEAN NOT NULL DEFAULT 1,
 allow_manage_domains BOOLEAN NOT NULL DEFAULT 1,
 allow_manage_databases BOOLEAN NOT NULL DEFAULT 1,
 allow_manage_ftp BOOLEAN NOT NULL DEFAULT 1,
 created_utc DATETIME(6) NOT NULL,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (plan_id),
 UNIQUE KEY ux_reseller_plan_code (plan_code),
 CONSTRAINT ck_reseller_plan_policy CHECK (overuse_policy IN ('block','notify'))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS reseller_plan_links (
 account_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 reseller_plan_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 assigned_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (account_id),
 KEY ix_reseller_plan_links_plan (reseller_plan_id),
 CONSTRAINT fk_reseller_link_account FOREIGN KEY (account_id) REFERENCES panel_accounts(account_id),
 CONSTRAINT fk_reseller_link_plan FOREIGN KEY (reseller_plan_id) REFERENCES reseller_plans(plan_id)
) ENGINE=InnoDB DEFAULT CHARSET=ascii COLLATE=ascii_bin;

-- Carry over assignments made with migration 053 (a shared hosting plan): each distinct hosting plan becomes one reseller
-- plan that keeps its website cap and leaves everything else unlimited. reseller_plan_assignments is no longer read.
INSERT IGNORE INTO reseller_plans (plan_id,plan_code,display_name,enabled,max_websites,created_utc,updated_utc)
SELECT UUID(),CONCAT('legacy-',LEFT(h.plan_code,55)),LEFT(CONCAT('Gói cũ · ',h.display_name),128),1,h.max_websites,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)
FROM hosting_service_plans h WHERE h.plan_id IN (SELECT plan_id FROM reseller_plan_assignments);
INSERT IGNORE INTO reseller_plan_links (account_id,reseller_plan_id,assigned_utc)
SELECT a.account_id,r.plan_id,a.assigned_utc FROM reseller_plan_assignments a
JOIN hosting_service_plans h ON h.plan_id=a.plan_id
JOIN reseller_plans r ON r.plan_code=CONCAT('legacy-',LEFT(h.plan_code,55));
