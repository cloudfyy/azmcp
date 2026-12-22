BEGIN;

CREATE SCHEMA IF NOT EXISTS isolation;

CREATE TABLE IF NOT EXISTS isolation.operations (
    operation_id uuid PRIMARY KEY,
    inventory_generation_id uuid NOT NULL REFERENCES inventory.generations(generation_id),
    actor_id text NOT NULL,
    target text NOT NULL,
    hostname text,
    port integer CHECK (port BETWEEN 1 AND 65535),
    request_path text,
    ticket text NOT NULL,
    resource_id text NOT NULL,
    public_network_access_before text NOT NULL,
    site_state_before text NOT NULL,
    baseline_etag text,
    baseline_hash text NOT NULL CHECK (char_length(baseline_hash) = 64),
    plan_digest text NOT NULL UNIQUE CHECK (char_length(plan_digest) = 64),
    status text NOT NULL CONSTRAINT operations_status_check CHECK (
        status IN ('preview', 'applying', 'verified', 'failed', 'needs_reconciliation')
    ),
    created_at timestamptz NOT NULL DEFAULT now(),
    expires_at timestamptz NOT NULL,
    completed_at timestamptz,
    outcome text,
    manual_rollback_steps jsonb NOT NULL CHECK (jsonb_typeof(manual_rollback_steps) = 'array')
);

CREATE INDEX IF NOT EXISTS isolation_operations_status_created_idx
    ON isolation.operations (status, created_at DESC);
CREATE INDEX IF NOT EXISTS isolation_operations_ticket_idx
    ON isolation.operations (ticket);
CREATE INDEX IF NOT EXISTS isolation_operations_generation_idx
    ON isolation.operations (inventory_generation_id);
CREATE INDEX IF NOT EXISTS isolation_operations_resource_id_idx
    ON isolation.operations (resource_id);

CREATE TABLE IF NOT EXISTS isolation.service_logs (
    log_id uuid PRIMARY KEY,
    logged_at timestamptz NOT NULL,
    level text NOT NULL,
    source_kind text NOT NULL,
    source_context text NOT NULL,
    message_template text NOT NULL,
    message text NOT NULL,
    exception_type text,
    operation_id uuid REFERENCES isolation.operations(operation_id),
    invocation_id uuid,
    properties jsonb NOT NULL DEFAULT '{}'::jsonb,
    environment text NOT NULL
);

CREATE INDEX IF NOT EXISTS isolation_service_logs_time_idx
    ON isolation.service_logs (logged_at DESC);
CREATE INDEX IF NOT EXISTS isolation_service_logs_source_idx
    ON isolation.service_logs (source_kind, logged_at DESC);
CREATE INDEX IF NOT EXISTS isolation_service_logs_operation_idx
    ON isolation.service_logs (operation_id, logged_at DESC)
    WHERE operation_id IS NOT NULL;

COMMIT;

-- Run the following grants separately as the database administrator after creating
-- the control-service Entra principal. Quote the exact principal identifier:
--
-- GRANT CONNECT ON DATABASE inventory TO "<control-service-principal>";
-- GRANT USAGE ON SCHEMA inventory TO "<control-service-principal>";
-- GRANT SELECT ON inventory.generations, inventory.mappings TO "<control-service-principal>";
-- GRANT USAGE ON SCHEMA isolation TO "<control-service-principal>";
-- GRANT SELECT, INSERT ON isolation.operations TO "<control-service-principal>";
-- GRANT UPDATE (status, completed_at, outcome) ON isolation.operations TO "<control-service-principal>";
-- GRANT INSERT ON isolation.service_logs TO "<control-service-principal>";
-- GRANT SELECT (log_id) ON isolation.service_logs TO "<control-service-principal>";
