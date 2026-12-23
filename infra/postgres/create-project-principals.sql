-- Run in postgres as the Entra administrator. Fill in the four values first.

SET azmcp.control_role = '<control-role>';
SET azmcp.control_object_id = '<control-object-id>';
SET azmcp.scanner_role = '<scanner-role>';
SET azmcp.scanner_object_id = '<scanner-object-id>';

BEGIN;

DO $principals$
DECLARE
    role_name text;
    object_id text;
BEGIN
    IF current_database() <> 'postgres' THEN
        RAISE EXCEPTION 'Create Entra principals in the postgres database';
    END IF;
    IF current_setting('azmcp.control_role') LIKE '<%'
       OR current_setting('azmcp.scanner_role') LIKE '<%'
       OR current_setting('azmcp.control_role') = current_setting('azmcp.scanner_role') THEN
        RAISE EXCEPTION 'Set two distinct dedicated project roles';
    END IF;
    -- Casts reject missing or malformed identity IDs before creating roles.
    PERFORM current_setting('azmcp.control_object_id')::uuid,
            current_setting('azmcp.scanner_object_id')::uuid;
    IF current_setting('azmcp.control_object_id')::uuid =
       current_setting('azmcp.scanner_object_id')::uuid THEN
        RAISE EXCEPTION 'Control and scanner managed identities must be distinct';
    END IF;

    FOR role_name, object_id IN
        SELECT * FROM (VALUES
            (current_setting('azmcp.control_role'), current_setting('azmcp.control_object_id')),
            (current_setting('azmcp.scanner_role'), current_setting('azmcp.scanner_object_id'))
        ) AS identities(role_name, object_id)
    LOOP
        IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = role_name) THEN
            RAISE EXCEPTION 'Role % already exists; verify its mapping or run the documented cleanup', role_name;
        END IF;
        PERFORM * FROM pg_catalog.pgaadauth_create_principal_with_oid(
            role_name, object_id, 'service', false, false
        );
    END LOOP;
END
$principals$;

COMMIT;
