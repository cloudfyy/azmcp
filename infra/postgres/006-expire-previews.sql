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
            'Expired',
            'Cancelled',
            'Isolated',
            'Failed',
            'ManualRequired'
        )
    );

CREATE INDEX IF NOT EXISTS isolation_operations_pending_expiry_idx
    ON isolation.operations (expires_at)
    WHERE status = 'PendingApproval';

COMMIT;

-- The existing control-principal grants are sufficient: UPDATE on status,
-- completed_at, outcome, last_error, and next_attempt_at.
