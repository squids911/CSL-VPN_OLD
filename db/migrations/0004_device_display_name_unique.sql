-- 0004_device_display_name_unique.sql
-- Device display names are operator-visible identifiers and must be unique
-- regardless of letter casing or surrounding whitespace.

WITH duplicates AS (
    SELECT id,
           row_number() OVER (PARTITION BY lower(btrim(display_name)) ORDER BY enrolled_at, id) AS ordinal
    FROM devices
)
UPDATE devices AS d
SET display_name = left(btrim(d.display_name), 88) || ' (' || right(d.id::text, 8) || ')'
FROM duplicates AS x
WHERE d.id = x.id AND x.ordinal > 1;

UPDATE devices SET display_name = btrim(display_name)
WHERE display_name <> btrim(display_name);

CREATE UNIQUE INDEX IF NOT EXISTS devices_display_name_lower_uq
    ON devices (lower(display_name));
