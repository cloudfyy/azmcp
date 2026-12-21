BEGIN;

ALTER TABLE isolation.operations
    DROP CONSTRAINT IF EXISTS operations_attempt_count_check,
    DROP CONSTRAINT IF EXISTS operations_status_check;

UPDATE isolation.operations
SET status = CASE status
    WHEN 'preview' THEN 'PendingApproval'
    WHEN 'applying' THEN 'Running'
    WHEN 'verified' THEN 'Isolated'
    WHEN 'failed' THEN 'Failed'
    WHEN 'needs_reconciliation' THEN 'ManualRequired'
    ELSE status
END;

ALTER TABLE isolation.operations
    ADD COLUMN IF NOT EXISTS queued_at timestamptz,
    ADD COLUMN IF NOT EXISTS started_at timestamptz,
    ADD COLUMN IF NOT EXISTS verifying_at timestamptz,
    ADD COLUMN IF NOT EXISTS attempt_count integer NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS next_attempt_at timestamptz,
    ADD COLUMN IF NOT EXISTS last_error text,
    ADD COLUMN IF NOT EXISTS lease_owner text,
    ADD COLUMN IF NOT EXISTS lease_expires_at timestamptz;

ALTER TABLE isolation.operations
    ADD CONSTRAINT operations_status_check CHECK (
        status IN (
            'PendingApproval',
            'Queued',
            'Running',
            'Verifying',
            'Isolated',
            'Failed',
            'ManualRequired'
        )
    );

ALTER TABLE isolation.operations
    ADD CONSTRAINT operations_attempt_count_check CHECK (attempt_count >= 0);

CREATE INDEX IF NOT EXISTS isolation_operations_worker_idx
    ON isolation.operations (
        status,
        next_attempt_at NULLS FIRST,
        queued_at NULLS FIRST,
        created_at,
        operation_id
    );

CREATE UNIQUE INDEX IF NOT EXISTS isolation_operations_active_resource_idx
    ON isolation.operations (resource_id)
    WHERE status IN ('Running', 'Verifying');

COMMIT;

-- Apply these column grants as the separate database administrator:
--
-- GRANT UPDATE (
--     status, queued_at, started_at, verifying_at, completed_at, outcome,
--     attempt_count, next_attempt_at, last_error, lease_owner, lease_expires_at
-- ) ON isolation.operations TO "<control-service-principal>";
