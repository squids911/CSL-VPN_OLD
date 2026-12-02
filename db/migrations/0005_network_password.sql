-- 0005_network_password.sql
-- One shared network password controls automatic first-time device enrollment.
-- The raw password is never persisted; PBKDF2-SHA256 salt and verifier are stored.
CREATE TABLE IF NOT EXISTS network_settings (
    id                  SMALLINT PRIMARY KEY CHECK (id = 1),
    password_salt       BYTEA NOT NULL,
    password_hash       BYTEA NOT NULL,
    password_updated_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    CONSTRAINT network_password_salt_length CHECK (octet_length(password_salt) = 16),
    CONSTRAINT network_password_hash_length CHECK (octet_length(password_hash) = 32)
);
