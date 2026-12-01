-- 0006_device_revocation_reason.sql
-- Distinguish automatic 14-day expiry (which may re-enroll with a new lease)
-- from an explicit administrator revocation (which remains blocked).
BEGIN;

ALTER TABLE devices
    ADD COLUMN revocation_reason TEXT;

UPDATE devices
SET revocation_reason = 'admin'
WHERE revoked_at IS NOT NULL;

ALTER TABLE devices
    ADD CONSTRAINT devices_revocation_reason_check
    CHECK (revocation_reason IS NULL OR revocation_reason IN ('admin', 'inactive'));

COMMIT;
