-- Set these three values, then execute the entire file on one application-database
-- connection as the schema owner or Entra administrator. Do not wrap it in another
-- transaction. With psql, use -X -v ON_ERROR_STOP=1 -f upgrade-to-current.sql.
-- Baseline DDL/grants mirror initialize-project.sql; migrations 007/008 are unchanged.
SET azmcp.expected_database = '<application-database>';
SET azmcp.control_role = '<control-role>';
SET azmcp.scanner_role = '<scanner-role>';
-- Opt in only after confirming this exact drift on an existing database.
-- This recognizes the old column signature; it does not change the inventory schema.
SET azmcp.allow_legacy_inventory_completed_at_not_null = 'off';
SET azmcp.upgrade_current_stage = 'not_started';
SET azmcp.upgrade_current_actions = '';
SET azmcp.upgrade_current_result = 'not_verified';

BEGIN;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '5s';

DO $upgrade$
DECLARE
    control_role text := current_setting('azmcp.control_role');
    scanner_role text := current_setting('azmcp.scanner_role');
    allow_legacy_inventory_completed_at_not_null boolean :=
        current_setting('azmcp.allow_legacy_inventory_completed_at_not_null')::boolean;
    ops regclass;
    required record;
    actual text;
    expected text;
    column_signature text;
    type_check text;
    baseline_check text;
    type_valid boolean;
    stage text;
    actions text := '';
    check_007 constant text := '(target_resource_type = ANY (ARRAY[''AppService''::text, ''VirtualMachine''::text]))';
    check_008 constant text := '(target_resource_type = ANY (ARRAY[''AppService''::text, ''VirtualMachine''::text, ''ApplicationGateway''::text]))';
BEGIN
    IF current_database() <> current_setting('azmcp.expected_database')
        OR current_database() IN ('postgres', 'template0', 'template1')
        OR current_database() LIKE '<%' THEN
        RAISE EXCEPTION 'Wrong database: connect to the configured application database, not %', current_database();
    END IF;
    IF control_role = scanner_role OR control_role LIKE '<%' OR scanner_role LIKE '<%'
        OR current_user IN (control_role, scanner_role)
        OR (SELECT count(*) FROM pg_roles WHERE rolname IN (control_role, scanner_role)
            AND NOT (rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls)) <> 2 THEN
        RAISE EXCEPTION 'Expected two distinct, existing, non-administrator project roles; run as the database administrator';
    END IF;
    IF NOT pg_try_advisory_xact_lock(214016583, 8) THEN
        RAISE EXCEPTION 'Another azmcp upgrade transaction is in progress';
    END IF;

    IF NOT EXISTS (SELECT FROM pg_namespace WHERE nspname IN ('inventory', 'isolation')) THEN
        IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = current_user AND rolsuper)
            AND NOT has_database_privilege(current_user, current_database(), 'CREATE') THEN
            RAISE EXCEPTION 'Creating the baseline requires CREATE on the application database';
        END IF;
        stage := 'empty';
        actions := 'initialize 000-006';

        CREATE SCHEMA inventory;
        CREATE SCHEMA isolation;

        CREATE TABLE inventory.generations (
            generation_id uuid PRIMARY KEY,
            started_at timestamptz NOT NULL,
            completed_at timestamptz,
            status text NOT NULL CONSTRAINT inventory_generations_status_check
                CHECK (status IN ('collecting', 'complete', 'failed')),
            CONSTRAINT inventory_generations_completion_check CHECK (completed_at IS NULL OR completed_at >= started_at),
            CONSTRAINT inventory_generations_complete_requires_time_check CHECK (status <> 'complete' OR completed_at IS NOT NULL)
        );
        CREATE INDEX inventory_generations_status_completed_idx ON inventory.generations (status, completed_at DESC);

        CREATE TABLE inventory.mappings (
            mapping_id uuid PRIMARY KEY,
            generation_id uuid NOT NULL REFERENCES inventory.generations(generation_id) ON DELETE CASCADE,
            ip_address inet,
            hostname text,
            resource_id text,
            ingress_path text,
            evidence_source text NOT NULL,
            observed_at timestamptz NOT NULL,
            CONSTRAINT inventory_mappings_target_check CHECK (ip_address IS NOT NULL OR hostname IS NOT NULL)
        );
        CREATE INDEX inventory_mappings_generation_ip_idx ON inventory.mappings (generation_id, ip_address) WHERE ip_address IS NOT NULL;
        CREATE INDEX inventory_mappings_generation_hostname_idx ON inventory.mappings (generation_id, lower(hostname)) WHERE hostname IS NOT NULL;

        CREATE TABLE inventory.scan_log (
            event_id uuid PRIMARY KEY,
            generation_id uuid NOT NULL REFERENCES inventory.generations(generation_id) ON DELETE CASCADE,
            observed_at timestamptz NOT NULL,
            level text NOT NULL,
            message text NOT NULL
        );
        CREATE INDEX inventory_scan_log_generation_time_idx ON inventory.scan_log (generation_id, observed_at DESC);

        CREATE TABLE isolation.operations (
            operation_id uuid PRIMARY KEY,
            inventory_generation_id uuid REFERENCES inventory.generations(generation_id),
            actor_id text NOT NULL,
            target text NOT NULL,
            hostname text,
            port integer CHECK (port BETWEEN 1 AND 65535),
            request_path text,
            ticket text NOT NULL,
            resource_id text NOT NULL,
            public_network_access_before text NOT NULL,
            site_state_before text NOT NULL,
            baseline_etag text,
            baseline_hash text NOT NULL CHECK (char_length(baseline_hash) = 64),
            plan_digest text NOT NULL UNIQUE CHECK (char_length(plan_digest) = 64),
            status text NOT NULL CONSTRAINT operations_status_check CHECK (status IN (
                'PendingApproval', 'Queued', 'Running', 'Verifying', 'Expired',
                'Cancelled', 'Isolated', 'Failed', 'ManualRequired'
            )),
            created_at timestamptz NOT NULL DEFAULT now(),
            expires_at timestamptz NOT NULL,
            completed_at timestamptz,
            outcome text,
            manual_rollback_steps jsonb NOT NULL CHECK (jsonb_typeof(manual_rollback_steps) = 'array'),
            queued_at timestamptz,
            started_at timestamptz,
            verifying_at timestamptz,
            attempt_count integer NOT NULL DEFAULT 0 CONSTRAINT operations_attempt_count_check CHECK (attempt_count >= 0),
            next_attempt_at timestamptz,
            last_error text,
            lease_owner text,
            lease_expires_at timestamptz
        );
        CREATE INDEX isolation_operations_status_created_idx ON isolation.operations (status, created_at DESC);
        CREATE INDEX isolation_operations_ticket_idx ON isolation.operations (ticket);
        CREATE INDEX isolation_operations_generation_idx ON isolation.operations (inventory_generation_id);
        CREATE INDEX isolation_operations_resource_id_idx ON isolation.operations (resource_id);
        CREATE INDEX isolation_operations_worker_idx ON isolation.operations
            (status, next_attempt_at NULLS FIRST, queued_at NULLS FIRST, created_at, operation_id);
        CREATE UNIQUE INDEX isolation_operations_active_resource_idx ON isolation.operations (resource_id)
            WHERE status IN ('Running', 'Verifying');
        CREATE INDEX isolation_operations_actor_target_idx ON isolation.operations (actor_id, lower(target), created_at DESC);
        CREATE INDEX isolation_operations_actor_hostname_idx ON isolation.operations (actor_id, lower(hostname), created_at DESC)
            WHERE hostname IS NOT NULL;
        CREATE INDEX isolation_operations_actor_resource_id_idx ON isolation.operations (actor_id, lower(resource_id), created_at DESC);
        CREATE INDEX isolation_operations_pending_expiry_idx ON isolation.operations (expires_at) WHERE status = 'PendingApproval';

        CREATE TABLE isolation.service_logs (
            log_id uuid PRIMARY KEY,
            logged_at timestamptz NOT NULL,
            level text NOT NULL,
            source_kind text NOT NULL,
            source_context text NOT NULL,
            message_template text NOT NULL,
            message text NOT NULL,
            exception_type text,
            operation_id uuid REFERENCES isolation.operations(operation_id),
            invocation_id uuid,
            properties jsonb NOT NULL DEFAULT '{}'::jsonb,
            environment text NOT NULL
        );
        CREATE INDEX isolation_service_logs_time_idx ON isolation.service_logs (logged_at DESC);
        CREATE INDEX isolation_service_logs_source_idx ON isolation.service_logs (source_kind, logged_at DESC);
        CREATE INDEX isolation_service_logs_operation_idx ON isolation.service_logs (operation_id, logged_at DESC) WHERE operation_id IS NOT NULL;

        CREATE TABLE isolation.notifications (
            notification_id uuid PRIMARY KEY,
            operation_id uuid NOT NULL REFERENCES isolation.operations(operation_id) ON DELETE RESTRICT,
            operation_status text NOT NULL,
            sender_user_id text NOT NULL,
            recipient_addresses jsonb NOT NULL CHECK (jsonb_typeof(recipient_addresses) = 'array'),
            subject text NOT NULL,
            body text NOT NULL,
            save_to_sent_items boolean NOT NULL DEFAULT false,
            status text NOT NULL CHECK (status IN ('Pending', 'Sending', 'Accepted', 'Failed')),
            attempt_count integer NOT NULL DEFAULT 0 CHECK (attempt_count >= 0),
            next_attempt_at timestamptz NOT NULL DEFAULT now(),
            lease_owner text,
            lease_expires_at timestamptz,
            last_error text,
            created_at timestamptz NOT NULL DEFAULT now(),
            accepted_at timestamptz,
            UNIQUE (operation_id, operation_status)
        );
        CREATE INDEX isolation_notifications_worker_idx ON isolation.notifications
            (status, next_attempt_at NULLS FIRST, created_at, notification_id);
        CREATE INDEX isolation_notifications_operation_idx ON isolation.notifications (operation_id, created_at DESC);
        CREATE INDEX isolation_notifications_accepted_idx ON isolation.notifications (accepted_at DESC) WHERE status = 'Accepted';

        EXECUTE format('GRANT CONNECT ON DATABASE %I TO %I, %I', current_database(), control_role, scanner_role);
        EXECUTE format('GRANT USAGE ON SCHEMA inventory, isolation TO %I', control_role);
        EXECUTE format('GRANT SELECT ON inventory.generations, inventory.mappings TO %I', control_role);
        EXECUTE format('GRANT SELECT, INSERT ON isolation.operations TO %I', control_role);
        EXECUTE format('GRANT UPDATE (status, completed_at, outcome, queued_at, started_at, verifying_at, attempt_count, next_attempt_at, last_error, lease_owner, lease_expires_at) ON isolation.operations TO %I', control_role);
        EXECUTE format('GRANT INSERT ON isolation.service_logs TO %I', control_role);
        EXECUTE format('GRANT SELECT (log_id) ON isolation.service_logs TO %I', control_role);
        EXECUTE format('GRANT SELECT, INSERT ON isolation.notifications TO %I', control_role);
        EXECUTE format('GRANT UPDATE (status, attempt_count, next_attempt_at, lease_owner, lease_expires_at, last_error, accepted_at) ON isolation.notifications TO %I', control_role);
        EXECUTE format('GRANT USAGE ON SCHEMA inventory TO %I', scanner_role);
        EXECUTE format('GRANT SELECT, INSERT ON inventory.generations, inventory.mappings TO %I', scanner_role);
        EXECUTE format('GRANT INSERT ON inventory.scan_log TO %I', scanner_role);
    END IF;

    -- Recognize the 006 baseline, including worker columns and the concurrency guard.
    -- A trailing ! denotes NOT NULL; a suffix after = denotes a required default.
    FOR required IN SELECT * FROM (VALUES
        ('inventory.generations', 'generation_id:uuid!,started_at:timestamptz!,completed_at:timestamptz,status:text!'),
        ('inventory.mappings', 'mapping_id:uuid!,generation_id:uuid!,ip_address:inet,hostname:text,resource_id:text,ingress_path:text,evidence_source:text!,observed_at:timestamptz!'),
        ('inventory.scan_log', 'event_id:uuid!,generation_id:uuid!,observed_at:timestamptz!,level:text!,message:text!'),
        ('isolation.operations', 'operation_id:uuid!,inventory_generation_id:uuid,actor_id:text!,target:text!,hostname:text,port:int4,request_path:text,ticket:text!,resource_id:text!,public_network_access_before:text!,site_state_before:text!,baseline_etag:text,baseline_hash:text!,plan_digest:text!,status:text!,created_at:timestamptz!=now(),expires_at:timestamptz!,completed_at:timestamptz,outcome:text,manual_rollback_steps:jsonb!,queued_at:timestamptz,started_at:timestamptz,verifying_at:timestamptz,attempt_count:int4!=0,next_attempt_at:timestamptz,last_error:text,lease_owner:text,lease_expires_at:timestamptz'),
        ('isolation.service_logs', 'log_id:uuid!,logged_at:timestamptz!,level:text!,source_kind:text!,source_context:text!,message_template:text!,message:text!,exception_type:text,operation_id:uuid,invocation_id:uuid,properties:jsonb!=''{}''::jsonb,environment:text!'),
        ('isolation.notifications', 'notification_id:uuid!,operation_id:uuid!,operation_status:text!,sender_user_id:text!,recipient_addresses:jsonb!,subject:text!,body:text!,save_to_sent_items:bool!=false,status:text!,attempt_count:int4!=0,next_attempt_at:timestamptz!=now(),lease_owner:text,lease_expires_at:timestamptz,last_error:text,created_at:timestamptz!=now(),accepted_at:timestamptz')
    ) AS baseline(table_name, signature) LOOP
        SELECT string_agg(a.attname || ':' || t.typname || CASE WHEN a.attnotnull THEN '!' ELSE '' END
                    || COALESCE('=' || pg_get_expr(d.adbin, d.adrelid), ''), ',' ORDER BY a.attname COLLATE "C")
        INTO actual
        FROM pg_attribute a
        JOIN pg_type t ON t.oid = a.atttypid AND t.typnamespace = 'pg_catalog'::regnamespace
        JOIN pg_class c ON c.oid = a.attrelid AND c.relkind = 'r' AND c.relpersistence = 'p'
        LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
                WHERE a.attrelid = to_regclass(required.table_name) AND a.attnum > 0 AND NOT a.attisdropped
                    AND NOT (required.table_name = 'isolation.operations'
              AND a.attname IN ('target_resource_type', 'baseline_state', 'waf_write_reconciled_at'));
                SELECT string_agg(value, ',' ORDER BY split_part(value, ':', 1) COLLATE "C") INTO expected
                FROM unnest(string_to_array(required.signature, ',')) AS item(value);
                IF actual IS DISTINCT FROM expected THEN
                        IF allow_legacy_inventory_completed_at_not_null
                                AND required.table_name = 'inventory.generations'
                                AND actual = replace(expected, 'completed_at:timestamptz,', 'completed_at:timestamptz!,') THEN
                                RAISE NOTICE 'Recognized inventory.generations.completed_at NOT NULL; inventory schema left unchanged';
                                CONTINUE;
                        END IF;
            RAISE EXCEPTION 'Unrecognized 006 columns in %', required.table_name
                USING DETAIL = format('Expected: %s; found: %s', required.signature, COALESCE(actual, '<missing>'));
        END IF;
    END LOOP;

    ops := 'isolation.operations'::regclass;
    IF NOT EXISTS (SELECT FROM pg_constraint WHERE conrelid = ops AND contype = 'p'
            AND pg_get_constraintdef(oid) = 'PRIMARY KEY (operation_id)' AND convalidated)
        OR NOT EXISTS (SELECT FROM pg_constraint WHERE conrelid = ops AND contype = 'u'
            AND pg_get_constraintdef(oid) = 'UNIQUE (plan_digest)' AND convalidated)
        OR NOT EXISTS (SELECT FROM pg_constraint WHERE conrelid = ops AND contype = 'c' AND convalidated
            AND conname = 'operations_status_check'
            AND pg_get_expr(conbin, conrelid) = '(status = ANY (ARRAY[''PendingApproval''::text, ''Queued''::text, ''Running''::text, ''Verifying''::text, ''Expired''::text, ''Cancelled''::text, ''Isolated''::text, ''Failed''::text, ''ManualRequired''::text]))')
        OR NOT EXISTS (SELECT FROM pg_index WHERE indrelid = ops AND indisvalid AND indisunique
            AND pg_get_indexdef(indexrelid) = 'CREATE UNIQUE INDEX isolation_operations_active_resource_idx ON isolation.operations USING btree (resource_id) WHERE (status = ANY (ARRAY[''Running''::text, ''Verifying''::text]))') THEN
        RAISE EXCEPTION 'Unrecognized operations primary key, plan digest uniqueness, status CHECK, or active-resource index';
    END IF;
    IF NOT (has_database_privilege(control_role, current_database(), 'CONNECT')
        AND has_database_privilege(scanner_role, current_database(), 'CONNECT')
        AND has_schema_privilege(control_role, 'inventory', 'USAGE')
        AND has_schema_privilege(control_role, 'isolation', 'USAGE')
        AND has_schema_privilege(scanner_role, 'inventory', 'USAGE')
        AND NOT has_schema_privilege(scanner_role, 'isolation', 'USAGE')
        AND has_table_privilege(control_role, 'inventory.generations', 'SELECT')
        AND has_table_privilege(control_role, 'inventory.mappings', 'SELECT')
        AND has_table_privilege(control_role, ops, 'SELECT')
        AND has_table_privilege(control_role, ops, 'INSERT')
        AND has_column_privilege(control_role, ops, 'status', 'UPDATE')
        AND NOT has_table_privilege(control_role, ops, 'UPDATE')
        AND has_table_privilege(scanner_role, 'inventory.generations', 'INSERT')
        AND has_table_privilege(scanner_role, 'inventory.mappings', 'INSERT')
        AND has_table_privilege(scanner_role, 'inventory.scan_log', 'INSERT')) THEN
        RAISE EXCEPTION 'Project roles do not match required inventory and isolation privileges';
    END IF;

    SELECT string_agg(a.attname || ':' || format_type(a.atttypid, a.atttypmod)
                        || CASE WHEN a.attnotnull THEN '!' ELSE '' END
                        || COALESCE('=' || pg_get_expr(d.adbin, d.adrelid), ''), ',' ORDER BY a.attname)
    INTO column_signature
    FROM pg_attribute a
    LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
    WHERE a.attrelid = ops AND a.attnum > 0 AND NOT a.attisdropped
      AND a.attname IN ('target_resource_type', 'baseline_state', 'waf_write_reconciled_at');

    SELECT pg_get_expr(conbin, conrelid), convalidated INTO type_check, type_valid
    FROM pg_constraint WHERE conrelid = ops AND conname = 'operations_target_resource_type_check';
    SELECT pg_get_expr(conbin, conrelid) INTO baseline_check
    FROM pg_constraint WHERE conrelid = ops AND conname = 'operations_baseline_state_check' AND convalidated;

    IF column_signature IS NULL AND type_check IS NULL AND NOT EXISTS (
        SELECT FROM pg_constraint WHERE conrelid = ops
        AND conname IN ('operations_target_resource_type_check', 'operations_baseline_state_check')) THEN
        stage := COALESCE(stage, '006');
        ALTER TABLE isolation.operations
            ADD COLUMN target_resource_type text NOT NULL DEFAULT 'AppService',
            ADD COLUMN baseline_state jsonb NOT NULL DEFAULT '{}'::jsonb,
            ADD CONSTRAINT operations_target_resource_type_check CHECK (target_resource_type IN ('AppService', 'VirtualMachine')),
            ADD CONSTRAINT operations_baseline_state_check CHECK (jsonb_typeof(baseline_state) = 'object');
        actions := concat_ws(' -> ', NULLIF(actions, ''), '007');
    ELSIF baseline_check = '(jsonb_typeof(baseline_state) = ''object''::text)' THEN
        IF column_signature = 'baseline_state:jsonb!=''{}''::jsonb,target_resource_type:text!=''AppService''::text'
            AND type_check = check_007 AND type_valid THEN
            stage := '007';
        ELSIF column_signature = 'baseline_state:jsonb!=''{}''::jsonb,target_resource_type:text!=''AppService''::text,waf_write_reconciled_at:timestamp with time zone'
            AND type_check = check_008 THEN
            stage := CASE WHEN type_valid THEN '008' ELSE '008_unvalidated' END;
        END IF;
    END IF;

    IF stage IS NULL THEN
        RAISE EXCEPTION 'Unrecognized 007/008 columns or CHECK constraints'
            USING DETAIL = format('Columns: %s; type CHECK: %s (validated: %s); baseline CHECK: %s',
                column_signature, type_check, type_valid, baseline_check);
    END IF;
    IF stage IN ('empty', '006', '007') THEN
        ALTER TABLE isolation.operations
            ADD COLUMN waf_write_reconciled_at timestamptz,
            DROP CONSTRAINT operations_target_resource_type_check,
            ADD CONSTRAINT operations_target_resource_type_check
                CHECK (target_resource_type IN ('AppService', 'VirtualMachine', 'ApplicationGateway')) NOT VALID;
        actions := concat_ws(' -> ', NULLIF(actions, ''), '008');
    END IF;
    IF has_column_privilege(control_role, ops, 'waf_write_reconciled_at', 'UPDATE') THEN
        RAISE EXCEPTION 'Control role must not be able to update waf_write_reconciled_at';
    END IF;
    PERFORM set_config('azmcp.upgrade_current_stage', stage, false);
    PERFORM set_config('azmcp.upgrade_current_actions', actions, false);
END
$upgrade$;
COMMIT;

-- Like 008, release the ALTER's exclusive lock before scanning existing rows.
BEGIN;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '5s';
DO $verify$
DECLARE
    is_valid boolean;
    control_role text := current_setting('azmcp.control_role');
BEGIN
    IF current_setting('azmcp.upgrade_current_stage') NOT IN ('empty', '006', '007', '008', '008_unvalidated')
        OR current_database() <> current_setting('azmcp.expected_database') THEN
        RAISE EXCEPTION 'Installation did not complete successfully on this connection';
    END IF;
    IF NOT pg_try_advisory_xact_lock(214016583, 8) THEN
        RAISE EXCEPTION 'Another azmcp upgrade transaction is in progress; rerun to finish verification';
    END IF;
    SELECT convalidated INTO STRICT is_valid FROM pg_constraint
    WHERE conrelid = 'isolation.operations'::regclass AND conname = 'operations_target_resource_type_check'
        AND pg_get_expr(conbin, conrelid) = '(target_resource_type = ANY (ARRAY[''AppService''::text, ''VirtualMachine''::text, ''ApplicationGateway''::text]))';
    IF NOT is_valid THEN
        ALTER TABLE isolation.operations VALIDATE CONSTRAINT operations_target_resource_type_check;
        PERFORM set_config('azmcp.upgrade_current_actions', concat_ws(' -> ',
            NULLIF(current_setting('azmcp.upgrade_current_actions'), ''), 'validate 008 CHECK'), false);
    END IF;
    IF NOT EXISTS (SELECT FROM pg_constraint WHERE conrelid = 'isolation.operations'::regclass
        AND conname = 'operations_target_resource_type_check' AND convalidated)
        OR NOT has_column_privilege(control_role, 'isolation.operations', 'waf_write_reconciled_at', 'SELECT')
        OR has_column_privilege(control_role, 'isolation.operations', 'waf_write_reconciled_at', 'UPDATE') THEN
        RAISE EXCEPTION 'Final WAF constraint or reconciliation privilege verification failed';
    END IF;
    PERFORM set_config('azmcp.upgrade_current_result',
        CASE WHEN current_setting('azmcp.upgrade_current_actions') = '' THEN 'UP_TO_DATE' ELSE 'UPGRADED' END, false);
END
$verify$;
COMMIT;

SELECT current_database() AS application_database,
    current_setting('azmcp.upgrade_current_stage') AS detected_version,
    COALESCE(NULLIF(current_setting('azmcp.upgrade_current_actions'), ''), 'none') AS actions,
    CASE WHEN current_setting('azmcp.upgrade_current_result') <> 'not_verified' THEN '008' END AS verified_version,
    CASE WHEN current_setting('azmcp.upgrade_current_result') <> 'not_verified' THEN true END AS waf_check_validated,
    CASE WHEN current_setting('azmcp.upgrade_current_result') <> 'not_verified' THEN false END AS control_can_update_waf_reconciliation,
    current_setting('azmcp.upgrade_current_result') AS result;
