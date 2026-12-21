BEGIN;

CREATE TABLE IF NOT EXISTS isolation.notifications (
    notification_id uuid PRIMARY KEY,
    operation_id uuid NOT NULL REFERENCES isolation.operations(operation_id) ON DELETE RESTRICT,
    operation_status text NOT NULL,
    sender_user_id text NOT NULL,
    recipient_addresses jsonb NOT NULL CHECK (jsonb_typeof(recipient_addresses) = 'array'),
    subject text NOT NULL,
    body text NOT NULL,
    save_to_sent_items boolean NOT NULL DEFAULT false,
    status text NOT NULL CHECK (
        status IN ('Pending', 'Sending', 'Accepted', 'Failed')
    ),
    attempt_count integer NOT NULL DEFAULT 0 CHECK (attempt_count >= 0),
    next_attempt_at timestamptz NOT NULL DEFAULT now(),
    lease_owner text,
    lease_expires_at timestamptz,
    last_error text,
    created_at timestamptz NOT NULL DEFAULT now(),
    accepted_at timestamptz,
    UNIQUE (operation_id, operation_status)
);

CREATE INDEX IF NOT EXISTS isolation_notifications_worker_idx
    ON isolation.notifications (
        status,
        next_attempt_at NULLS FIRST,
        created_at,
        notification_id
    );

CREATE INDEX IF NOT EXISTS isolation_notifications_operation_idx
    ON isolation.notifications (operation_id, created_at DESC);

CREATE INDEX IF NOT EXISTS isolation_notifications_accepted_idx
    ON isolation.notifications (accepted_at DESC)
    WHERE status = 'Accepted';

COMMIT;

-- Apply these grants as the separate database administrator:
--
-- GRANT INSERT ON isolation.notifications TO "<control-service-principal>";
-- GRANT SELECT ON isolation.notifications TO "<control-service-principal>";
-- GRANT UPDATE (
--     status, attempt_count, next_attempt_at, lease_owner, lease_expires_at,
--     last_error, accepted_at
-- ) ON isolation.notifications TO "<control-service-principal>";
