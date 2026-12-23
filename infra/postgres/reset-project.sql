-- DESTRUCTIVE: run once in the application database and once in postgres.
-- Edit all three settings before each run. See docs/postgres-control-principal.md.
SET azmcp.expected_database = '<database>';
SET azmcp.control_role = '<control-role>';
SET azmcp.scanner_role = '<scanner-role>';

BEGIN;

DO $reset$
DECLARE
    expected_database text := current_setting('azmcp.expected_database');
    role_name text;
BEGIN
    IF expected_database LIKE '<%' OR current_database() <> expected_database THEN
        RAISE EXCEPTION 'Wrong database: connected to %, expected %', current_database(), expected_database;
    END IF;
    IF current_setting('azmcp.control_role') LIKE '<%'
       OR current_setting('azmcp.scanner_role') LIKE '<%'
       OR current_setting('azmcp.control_role') = current_setting('azmcp.scanner_role') THEN
        RAISE EXCEPTION 'Set two distinct dedicated project roles before cleanup';
    END IF;

    -- Drop the known tables together so internal foreign keys do not require CASCADE.
    DROP TABLE IF EXISTS isolation.notifications, isolation.service_logs, isolation.operations,
        inventory.scan_log, inventory.mappings, inventory.generations RESTRICT;
    DROP SCHEMA IF EXISTS isolation RESTRICT;
    DROP SCHEMA IF EXISTS inventory RESTRICT;

    FOREACH role_name IN ARRAY ARRAY[
        current_setting('azmcp.control_role'),
        current_setting('azmcp.scanner_role')
    ] LOOP
        IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = role_name) THEN
            IF role_name IN (current_user, session_user)
               OR EXISTS (SELECT 1 FROM pg_roles WHERE rolname = role_name
                          AND (rolsuper OR rolcreatedb OR rolcreaterole)) THEN
                RAISE EXCEPTION 'Refusing to modify privileged or current role %', role_name;
            END IF;
            EXECUTE format('REVOKE CONNECT ON DATABASE %I FROM %I', current_database(), role_name);
        END IF;
    END LOOP;
END
$reset$;

COMMIT;
