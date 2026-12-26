-- Password-protected website directories (option B of docs/password-protected-directories.md).
-- Users and PBKDF2 password hashes live here, per website; the Agent writes them into a per-site file that an IIS module reads.
-- No Windows accounts are created. Only hashes are stored, never a password. Feature flag ESC_PANEL_PROTECTED_DIRS (default off).

CREATE TABLE IF NOT EXISTS website_protected_dirs (
 dir_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 dir_path VARCHAR(200) CHARACTER SET ascii COLLATE ascii_general_ci NOT NULL,
 realm VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (dir_id),
 UNIQUE KEY ux_protected_dir_path (site_id,dir_path),
 CONSTRAINT fk_protected_dir_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS website_protected_dir_users (
 user_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 dir_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 login_name VARCHAR(32) CHARACTER SET ascii COLLATE ascii_general_ci NOT NULL,
 password_hash VARCHAR(200) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 created_utc DATETIME(6) NOT NULL,
 updated_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (user_id),
 UNIQUE KEY ux_protected_dir_user (dir_id,login_name),
 CONSTRAINT fk_protected_user_dir FOREIGN KEY (dir_id) REFERENCES website_protected_dirs(dir_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
