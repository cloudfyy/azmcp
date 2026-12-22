BEGIN;

ALTER TABLE isolation.operations
    DROP CONSTRAINT IF EXISTS operations_status_check;

ALTER TABLE isolation.operations
    ADD CONSTRAINT operations_status_check CHECK (
        status IN (
            'PendingApproval',
            'Queued',
            'Running',
            'Verifying',
            'Cancelled',
            'Isolated',
            'Failed',
            'ManualRequired'
        )
    );

CREATE INDEX IF NOT EXISTS isolation_operations_actor_target_idx
    ON isolation.operations (actor_id, lower(target), created_at DESC);

CREATE INDEX IF NOT EXISTS isolation_operations_actor_hostname_idx
    ON isolation.operations (actor_id, lower(hostname), created_at DESC)
    WHERE hostname IS NOT NULL;

CREATE INDEX IF NOT EXISTS isolation_operations_actor_resource_id_idx
    ON isolation.operations (actor_id, lower(resource_id), created_at DESC);

COMMIT;

-- The existing control-principal grants are sufficient for cancellation:
-- SELECT on isolation.operations plus UPDATE on status, completed_at, outcome,
-- last_error, and next_attempt_at.
