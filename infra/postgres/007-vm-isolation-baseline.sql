BEGIN;

ALTER TABLE isolation.operations
    ADD COLUMN IF NOT EXISTS target_resource_type text NOT NULL DEFAULT 'AppService',
    ADD COLUMN IF NOT EXISTS baseline_state jsonb NOT NULL DEFAULT '{}'::jsonb;

ALTER TABLE isolation.operations
    DROP CONSTRAINT IF EXISTS operations_target_resource_type_check,
    DROP CONSTRAINT IF EXISTS operations_baseline_state_check;

ALTER TABLE isolation.operations
    ADD CONSTRAINT operations_target_resource_type_check
        CHECK (target_resource_type IN ('AppService', 'VirtualMachine')),
    ADD CONSTRAINT operations_baseline_state_check
        CHECK (jsonb_typeof(baseline_state) = 'object');

COMMIT;

-- Existing table-level SELECT and INSERT grants cover these new columns.
-- No automatic rollback is performed; VM baseline_state records the original
-- per-NIC NSG association needed to run the preview's manual rollback commands.
