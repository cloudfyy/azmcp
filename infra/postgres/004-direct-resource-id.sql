BEGIN;

ALTER TABLE isolation.operations
    ALTER COLUMN inventory_generation_id DROP NOT NULL;

COMMIT;
