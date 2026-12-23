-- Run in the application database as the Entra administrator after creating both roles.
-- This is a fresh-database baseline, not an upgrade migration.
SET azmcp.expected_database = '<application-database>';
SET azmcp.control_role = '<control-role>';
SET azmcp.scanner_role = '<scanner-role>';

BEGIN;

DO $check$
BEGIN
    IF current_setting('azmcp.expected_database') LIKE '<%'
       OR current_database() <> current_setting('azmcp.expected_database')
       OR current_database() = 'postgres' THEN
        RAISE EXCEPTION 'Connect to the configured application database, not %', current_database();
    END IF;
    IF current_setting('azmcp.control_role') LIKE '<%'
       OR current_setting('azmcp.scanner_role') LIKE '<%'
       OR current_setting('azmcp.control_role') = current_setting('azmcp.scanner_role')
       OR NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = current_setting('azmcp.control_role'))
       OR NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = current_setting('azmcp.scanner_role')) THEN
        RAISE EXCEPTION 'Create and configure the two distinct project roles first';
    END IF;
END
$check$;

CREATE SCHEMA inventory;
CREATE SCHEMA isolation;

CREATE TABLE inventory.generations (
    generation_id uuid PRIMARY KEY,
    started_at timestamptz NOT NULL,
    completed_at timestamptz,
    status text NOT NULL CONSTRAINT inventory_generations_status_check
        CHECK (status IN ('collecting', 'complete', 'failed')),
    CONSTRAINT inventory_generations_completion_check CHECK (completed_at IS NULL OR completed_at >= started_at),
    CONSTRAINT inventory_generations_complete_requires_time_check CHECK (status <> 'complete' OR completed_at IS NOT NULL)
);
CREATE INDEX inventory_generations_status_completed_idx ON inventory.generations (status, completed_at DESC);

CREATE TABLE inventory.mappings (
    mapping_id uuid PRIMARY KEY,
    generation_id uuid NOT NULL REFERENCES inventory.generations(generation_id) ON DELETE CASCADE,
    ip_address inet,
    hostname text,
    resource_id text,
    ingress_path text,
    evidence_source text NOT NULL,
    observed_at timestamptz NOT NULL,
    CONSTRAINT inventory_mappings_target_check CHECK (ip_address IS NOT NULL OR hostname IS NOT NULL)
);
CREATE INDEX inventory_mappings_generation_ip_idx ON inventory.mappings (generation_id, ip_address) WHERE ip_address IS NOT NULL;
CREATE INDEX inventory_mappings_generation_hostname_idx ON inventory.mappings (generation_id, lower(hostname)) WHERE hostname IS NOT NULL;

CREATE TABLE inventory.scan_log (
    event_id uuid PRIMARY KEY,
    generation_id uuid NOT NULL REFERENCES inventory.generations(generation_id) ON DELETE CASCADE,
    observed_at timestamptz NOT NULL,
    level text NOT NULL,
    message text NOT NULL
);
CREATE INDEX inventory_scan_log_generation_time_idx ON inventory.scan_log (generation_id, observed_at DESC);

CREATE TABLE isolation.operations (
    operation_id uuid PRIMARY KEY,
    inventory_generation_id uuid REFERENCES inventory.generations(generation_id),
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
    status text NOT NULL CONSTRAINT operations_status_check CHECK (status IN (
        'PendingApproval', 'Queued', 'Running', 'Verifying', 'Expired',
        'Cancelled', 'Isolated', 'Failed', 'ManualRequired'
    )),
    created_at timestamptz NOT NULL DEFAULT now(),
    expires_at timestamptz NOT NULL,
    completed_at timestamptz,
    outcome text,
    manual_rollback_steps jsonb NOT NULL CHECK (jsonb_typeof(manual_rollback_steps) = 'array'),
    queued_at timestamptz,
    started_at timestamptz,
    verifying_at timestamptz,
    attempt_count integer NOT NULL DEFAULT 0 CONSTRAINT operations_attempt_count_check CHECK (attempt_count >= 0),
    next_attempt_at timestamptz,
    last_error text,
    lease_owner text,
    lease_expires_at timestamptz
);
CREATE INDEX isolation_operations_status_created_idx ON isolation.operations (status, created_at DESC);
CREATE INDEX isolation_operations_ticket_idx ON isolation.operations (ticket);
CREATE INDEX isolation_operations_generation_idx ON isolation.operations (inventory_generation_id);
CREATE INDEX isolation_operations_resource_id_idx ON isolation.operations (resource_id);
CREATE INDEX isolation_operations_worker_idx ON isolation.operations
    (status, next_attempt_at NULLS FIRST, queued_at NULLS FIRST, created_at, operation_id);
CREATE UNIQUE INDEX isolation_operations_active_resource_idx ON isolation.operations (resource_id)
    WHERE status IN ('Running', 'Verifying');
CREATE INDEX isolation_operations_actor_target_idx ON isolation.operations (actor_id, lower(target), created_at DESC);
CREATE INDEX isolation_operations_actor_hostname_idx ON isolation.operations (actor_id, lower(hostname), created_at DESC)
    WHERE hostname IS NOT NULL;
CREATE INDEX isolation_operations_actor_resource_id_idx ON isolation.operations (actor_id, lower(resource_id), created_at DESC);
CREATE INDEX isolation_operations_pending_expiry_idx ON isolation.operations (expires_at) WHERE status = 'PendingApproval';

CREATE TABLE isolation.service_logs (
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
CREATE INDEX isolation_service_logs_time_idx ON isolation.service_logs (logged_at DESC);
CREATE INDEX isolation_service_logs_source_idx ON isolation.service_logs (source_kind, logged_at DESC);
CREATE INDEX isolation_service_logs_operation_idx ON isolation.service_logs (operation_id, logged_at DESC) WHERE operation_id IS NOT NULL;

CREATE TABLE isolation.notifications (
    notification_id uuid PRIMARY KEY,
    operation_id uuid NOT NULL REFERENCES isolation.operations(operation_id) ON DELETE RESTRICT,
    operation_status text NOT NULL,
    sender_user_id text NOT NULL,
    recipient_addresses jsonb NOT NULL CHECK (jsonb_typeof(recipient_addresses) = 'array'),
    subject text NOT NULL,
    body text NOT NULL,
    save_to_sent_items boolean NOT NULL DEFAULT false,
    status text NOT NULL CHECK (status IN ('Pending', 'Sending', 'Accepted', 'Failed')),
    attempt_count integer NOT NULL DEFAULT 0 CHECK (attempt_count >= 0),
    next_attempt_at timestamptz NOT NULL DEFAULT now(),
    lease_owner text,
    lease_expires_at timestamptz,
    last_error text,
    created_at timestamptz NOT NULL DEFAULT now(),
    accepted_at timestamptz,
    UNIQUE (operation_id, operation_status)
);
CREATE INDEX isolation_notifications_worker_idx ON isolation.notifications
    (status, next_attempt_at NULLS FIRST, created_at, notification_id);
CREATE INDEX isolation_notifications_operation_idx ON isolation.notifications (operation_id, created_at DESC);
CREATE INDEX isolation_notifications_accepted_idx ON isolation.notifications (accepted_at DESC) WHERE status = 'Accepted';

DO $grants$
DECLARE
    control_role text := current_setting('azmcp.control_role');
    scanner_role text := current_setting('azmcp.scanner_role');
BEGIN
    EXECUTE format('GRANT CONNECT ON DATABASE %I TO %I, %I', current_database(), control_role, scanner_role);
    EXECUTE format('GRANT USAGE ON SCHEMA inventory, isolation TO %I', control_role);
    EXECUTE format('GRANT SELECT ON inventory.generations, inventory.mappings TO %I', control_role);
    EXECUTE format('GRANT SELECT, INSERT ON isolation.operations TO %I', control_role);
    EXECUTE format('GRANT UPDATE (status, completed_at, outcome, queued_at, started_at, verifying_at, attempt_count, next_attempt_at, last_error, lease_owner, lease_expires_at) ON isolation.operations TO %I', control_role);
    EXECUTE format('GRANT INSERT ON isolation.service_logs TO %I', control_role);
    EXECUTE format('GRANT SELECT (log_id) ON isolation.service_logs TO %I', control_role);
    EXECUTE format('GRANT SELECT, INSERT ON isolation.notifications TO %I', control_role);
    EXECUTE format('GRANT UPDATE (status, attempt_count, next_attempt_at, lease_owner, lease_expires_at, last_error, accepted_at) ON isolation.notifications TO %I', control_role);
    EXECUTE format('GRANT USAGE ON SCHEMA inventory TO %I', scanner_role);
    EXECUTE format('GRANT SELECT, INSERT ON inventory.generations, inventory.mappings TO %I', scanner_role);
    EXECUTE format('GRANT INSERT ON inventory.scan_log TO %I', scanner_role);
END
$grants$;

COMMIT;
