-- 0007_drop_enrollment_codes.sql
-- Enrollment codes were superseded by the shared-network-password flow: no
-- endpoint, client path or test has read this table since 1.0.0. Keeping an
-- unused, writable secret table is unnecessary attack surface, so drop it.
-- Safe to rerun on databases that never had the table.

BEGIN;

DROP TABLE IF EXISTS enrollment_codes;

COMMIT;
