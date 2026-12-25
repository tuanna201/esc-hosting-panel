-- Chunked browser uploads (up to 1 GiB). Bytes are staged on the panel host, never in this database;
-- the tables below only track the session, the received chunks and the queued agent operation.
-- Browser sessions last only 10 minutes, so each upload carries its own ticket (stored hashed): it lets one
-- upload finish after the sign-in session lapses, but never outlives the upload or a revoked sign-in.
CREATE TABLE website_file_uploads (
 upload_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 site_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 actor_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 session_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 ticket_sha256 CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 relative_path VARCHAR(512) NOT NULL,
 size_bytes BIGINT UNSIGNED NOT NULL,
 chunk_bytes INT UNSIGNED NOT NULL,
 sha256 CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
 state VARCHAR(16) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'uploading',
 operation_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 created_utc DATETIME(6) NOT NULL,
 expires_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (upload_id),
 KEY ix_file_upload_site_state (site_id,state),
 KEY ix_file_upload_expiry (state,expires_utc),
 CONSTRAINT fk_file_upload_site FOREIGN KEY (site_id) REFERENCES hosting_websites(site_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE website_file_upload_chunks (
 upload_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 chunk_index INT UNSIGNED NOT NULL,
 sha256 CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 received_utc DATETIME(6) NOT NULL,
 PRIMARY KEY (upload_id,chunk_index),
 CONSTRAINT fk_file_upload_chunk FOREIGN KEY (upload_id) REFERENCES website_file_uploads(upload_id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

ALTER TABLE website_file_operations
 ADD COLUMN upload_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 ADD KEY ix_file_operation_upload (upload_id);
