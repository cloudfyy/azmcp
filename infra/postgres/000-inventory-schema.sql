BEGIN;

CREATE SCHEMA IF NOT EXISTS inventory;

CREATE TABLE IF NOT EXISTS inventory.generations (
    generation_id uuid PRIMARY KEY,
    started_at timestamptz NOT NULL,
    completed_at timestamptz,
    status text NOT NULL
        CONSTRAINT inventory_generations_status_check
        CHECK (status IN ('collecting', 'complete', 'failed')),
    CONSTRAINT inventory_generations_completion_check CHECK (
        completed_at IS NULL OR completed_at >= started_at
    ),
    CONSTRAINT inventory_generations_complete_requires_time_check CHECK (
        status <> 'complete' OR completed_at IS NOT NULL
    )
);

CREATE INDEX IF NOT EXISTS inventory_generations_status_completed_idx
    ON inventory.generations (status, completed_at DESC);

CREATE TABLE IF NOT EXISTS inventory.mappings (
    mapping_id uuid PRIMARY KEY,
    generation_id uuid NOT NULL
        REFERENCES inventory.generations(generation_id)
        ON DELETE CASCADE,
    ip_address inet,
    hostname text,
    resource_id text,
    ingress_path text,
    evidence_source text NOT NULL,
    observed_at timestamptz NOT NULL,
    CONSTRAINT inventory_mappings_target_check CHECK (
        ip_address IS NOT NULL OR hostname IS NOT NULL
    )
);

CREATE INDEX IF NOT EXISTS inventory_mappings_generation_ip_idx
    ON inventory.mappings (generation_id, ip_address)
    WHERE ip_address IS NOT NULL;

CREATE INDEX IF NOT EXISTS inventory_mappings_generation_hostname_idx
    ON inventory.mappings (generation_id, lower(hostname))
    WHERE hostname IS NOT NULL;

CREATE TABLE IF NOT EXISTS inventory.scan_log (
    event_id uuid PRIMARY KEY,
    generation_id uuid NOT NULL
        REFERENCES inventory.generations(generation_id)
        ON DELETE CASCADE,
    observed_at timestamptz NOT NULL,
    level text NOT NULL,
    message text NOT NULL
);

CREATE INDEX IF NOT EXISTS inventory_scan_log_generation_time_idx
    ON inventory.scan_log (generation_id, observed_at DESC);

COMMIT;

-- Grants are applied separately by the database administrator.
-- The inventory scanner needs CONNECT on the database, USAGE on this schema,
-- SELECT/INSERT on generations and mappings, and INSERT on scan_log.
