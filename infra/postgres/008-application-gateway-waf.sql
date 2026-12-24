BEGIN;

SET LOCAL lock_timeout = '5s';

-- Apply after 007. Existing rows, privileges and baseline JSON are preserved.
ALTER TABLE isolation.operations
    ADD COLUMN IF NOT EXISTS waf_write_reconciled_at timestamptz,
    DROP CONSTRAINT operations_target_resource_type_check,
    ADD CONSTRAINT operations_target_resource_type_check
        CHECK (target_resource_type IN ('AppService', 'VirtualMachine', 'ApplicationGateway')) NOT VALID;

COMMIT;

-- Validate separately so the normal row scan does not hold the ALTER's exclusive lock.
BEGIN;
SET LOCAL lock_timeout = '5s';
ALTER TABLE isolation.operations VALIDATE CONSTRAINT operations_target_resource_type_check;
COMMIT;