-- DESTRUCTIVE: run in postgres only, after reset-project.sql in both databases.
-- These roles must be dedicated to this project, not shared with other applications.
SET azmcp.control_role = '<control-role>';
SET azmcp.control_object_id = '<control-object-id>';
SET azmcp.scanner_role = '<scanner-role>';
SET azmcp.scanner_object_id = '<scanner-object-id>';

BEGIN;

DO $reset_roles$
DECLARE
    role_name text;
    object_id text;
BEGIN
    IF current_database() <> 'postgres' THEN
        RAISE EXCEPTION 'Connect to postgres to remove project roles';
    END IF;
    IF current_setting('azmcp.control_role') LIKE '<%'
       OR current_setting('azmcp.scanner_role') LIKE '<%'
       OR current_setting('azmcp.control_role') = current_setting('azmcp.scanner_role') THEN
        RAISE EXCEPTION 'Set two distinct dedicated project roles before cleanup';
    END IF;
    PERFORM current_setting('azmcp.control_object_id')::uuid,
            current_setting('azmcp.scanner_object_id')::uuid;

    FOR role_name, object_id IN
        SELECT * FROM (VALUES
            (current_setting('azmcp.control_role'), current_setting('azmcp.control_object_id')),
            (current_setting('azmcp.scanner_role'), current_setting('azmcp.scanner_object_id'))
        ) AS identities(role_name, object_id)
    LOOP
        IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = role_name) THEN
            IF role_name IN (current_user, session_user)
               OR EXISTS (SELECT 1 FROM pg_roles WHERE rolname = role_name
                          AND (rolsuper OR rolcreatedb OR rolcreaterole))
               OR NOT EXISTS (
                   SELECT 1
                   FROM pg_catalog.pgaadauth_list_principals(false)
                       AS principal(db_role, principal_type, entra_object_id, tenant_id, is_mfa, is_admin)
                   WHERE principal.db_role::text = role_name
                     AND principal.entra_object_id::uuid = object_id::uuid
                     AND principal.principal_type = 'service'
                     AND principal.is_admin = 0
               ) THEN
                RAISE EXCEPTION 'Role % is privileged or does not match the specified Entra identity', role_name;
            END IF;
            EXECUTE format('DROP ROLE %I', role_name);
        END IF;
    END LOOP;
END
$reset_roles$;

COMMIT;
