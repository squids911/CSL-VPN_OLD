-- 0003_device_ip_binding.sql
-- SoftEther per-session source-IP policy must be applied before RADIUS
-- accepts a device. NULL means the current address policy has not yet been
-- confirmed by the SoftEther reconciler.
ALTER TABLE devices
    ADD COLUMN IF NOT EXISTS vpn_policy_synced_at TIMESTAMPTZ;
