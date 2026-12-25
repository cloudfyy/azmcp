-- Read-only project schema fingerprint. Run on the application database before upgrading.
-- The version describes the observed schema, not migration history or effective role permissions.
BEGIN TRANSACTION READ ONLY;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL statement_timeout = '10s';

WITH baseline(table_name, signature) AS (VALUES
    ('inventory.generations', 'generation_id:uuid!,started_at:timestamptz!,completed_at:timestamptz,status:text!'),
    ('inventory.mappings', 'mapping_id:uuid!,generation_id:uuid!,ip_address:inet,hostname:text,resource_id:text,ingress_path:text,evidence_source:text!,observed_at:timestamptz!'),
    ('inventory.scan_log', 'event_id:uuid!,generation_id:uuid!,observed_at:timestamptz!,level:text!,message:text!'),
    ('isolation.operations', 'operation_id:uuid!,inventory_generation_id:uuid,actor_id:text!,target:text!,hostname:text,port:int4,request_path:text,ticket:text!,resource_id:text!,public_network_access_before:text!,site_state_before:text!,baseline_etag:text,baseline_hash:text!,plan_digest:text!,status:text!,created_at:timestamptz!=now(),expires_at:timestamptz!,completed_at:timestamptz,outcome:text,manual_rollback_steps:jsonb!,queued_at:timestamptz,started_at:timestamptz,verifying_at:timestamptz,attempt_count:int4!=0,next_attempt_at:timestamptz,last_error:text,lease_owner:text,lease_expires_at:timestamptz'),
    ('isolation.service_logs', 'log_id:uuid!,logged_at:timestamptz!,level:text!,source_kind:text!,source_context:text!,message_template:text!,message:text!,exception_type:text,operation_id:uuid,invocation_id:uuid,properties:jsonb!=''{}''::jsonb,environment:text!'),
    ('isolation.notifications', 'notification_id:uuid!,operation_id:uuid!,operation_status:text!,sender_user_id:text!,recipient_addresses:jsonb!,subject:text!,body:text!,save_to_sent_items:bool!=false,status:text!,attempt_count:int4!=0,next_attempt_at:timestamptz!=now(),lease_owner:text,lease_expires_at:timestamptz,last_error:text,created_at:timestamptz!=now(),accepted_at:timestamptz')
), relation_columns AS (
    SELECT b.table_name, c.oid AS relation_id, a.attname, t.typname, a.attnotnull,
           format_type(a.atttypid, a.atttypmod) AS formatted_type,
           pg_get_expr(d.adbin, d.adrelid) AS default_expression
    FROM baseline b
    JOIN pg_class c ON c.oid = to_regclass(b.table_name) AND c.relkind = 'r' AND c.relpersistence = 'p'
    JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
    JOIN pg_type t ON t.oid = a.atttypid AND t.typnamespace = 'pg_catalog'::regnamespace
    LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
), compared AS (
    SELECT b.table_name, expected.signature AS expected, actual.signature AS actual
    FROM baseline b
    CROSS JOIN LATERAL (
        SELECT string_agg(value, ',' ORDER BY split_part(value, ':', 1) COLLATE "C") AS signature
        FROM unnest(string_to_array(b.signature, ',')) AS item(value)
    ) expected
    CROSS JOIN LATERAL (
        SELECT string_agg(c.attname || ':' || c.typname || CASE WHEN c.attnotnull THEN '!' ELSE '' END
                   || COALESCE('=' || c.default_expression, ''), ',' ORDER BY c.attname COLLATE "C") AS signature
        FROM relation_columns c
        WHERE c.table_name = b.table_name AND NOT (b.table_name = 'isolation.operations'
            AND c.attname IN ('target_resource_type', 'baseline_state', 'waf_write_reconciled_at'))
    ) actual
), profile AS (
    SELECT CASE
        WHEN NOT EXISTS (SELECT FROM pg_namespace WHERE nspname IN ('inventory', 'isolation')) THEN 'absent'
        WHEN bool_and(actual IS NOT DISTINCT FROM expected) THEN 'standard'
        WHEN bool_and(actual IS NOT DISTINCT FROM CASE WHEN table_name = 'inventory.generations'
            THEN replace(expected, 'completed_at:timestamptz,', 'completed_at:timestamptz!,') ELSE expected END)
            THEN 'legacy_completed_at_not_null'
        ELSE 'unrecognized'
    END AS baseline_profile
    FROM compared
), operation_columns AS (
    SELECT string_agg(attname || ':' || formatted_type || CASE WHEN attnotnull THEN '!' ELSE '' END
                || COALESCE('=' || default_expression, ''), ',' ORDER BY attname COLLATE "C") AS signature
    FROM relation_columns
    WHERE table_name = 'isolation.operations'
      AND attname IN ('target_resource_type', 'baseline_state', 'waf_write_reconciled_at')
), operation_constraints AS (
    SELECT conname, contype, convalidated, pg_get_constraintdef(oid) AS definition,
           pg_get_expr(conbin, conrelid) AS expression
    FROM pg_constraint
    WHERE conrelid = to_regclass('isolation.operations')
), observed AS (
    SELECT p.baseline_profile, CASE
        WHEN current_database() IN ('postgres', 'template0', 'template1') THEN 'not_application_database'
        WHEN p.baseline_profile = 'absent' THEN 'empty'
        WHEN p.baseline_profile = 'unrecognized'
          OR NOT EXISTS (SELECT FROM operation_constraints WHERE contype = 'p'
               AND definition = 'PRIMARY KEY (operation_id)' AND convalidated)
          OR NOT EXISTS (SELECT FROM operation_constraints WHERE contype = 'u'
               AND definition = 'UNIQUE (plan_digest)' AND convalidated)
          OR NOT EXISTS (SELECT FROM operation_constraints WHERE conname = 'operations_status_check'
               AND contype = 'c' AND convalidated
               AND expression = '(status = ANY (ARRAY[''PendingApproval''::text, ''Queued''::text, ''Running''::text, ''Verifying''::text, ''Expired''::text, ''Cancelled''::text, ''Isolated''::text, ''Failed''::text, ''ManualRequired''::text]))')
          OR NOT EXISTS (SELECT FROM pg_index WHERE indrelid = to_regclass('isolation.operations')
               AND indisvalid AND indisunique AND pg_get_indexdef(indexrelid) =
               'CREATE UNIQUE INDEX isolation_operations_active_resource_idx ON isolation.operations USING btree (resource_id) WHERE (status = ANY (ARRAY[''Running''::text, ''Verifying''::text]))')
            THEN 'unrecognized'
        WHEN cols.signature IS NULL AND type_check.conname IS NULL AND json_check.conname IS NULL THEN '006'
        WHEN json_check.contype = 'c' AND json_check.convalidated
          AND json_check.expression = '(jsonb_typeof(baseline_state) = ''object''::text)'
          AND type_check.contype = 'c' THEN CASE
            WHEN cols.signature = 'baseline_state:jsonb!=''{}''::jsonb,target_resource_type:text!=''AppService''::text'
              AND type_check.convalidated
              AND type_check.expression = '(target_resource_type = ANY (ARRAY[''AppService''::text, ''VirtualMachine''::text]))' THEN '007'
            WHEN cols.signature = 'baseline_state:jsonb!=''{}''::jsonb,target_resource_type:text!=''AppService''::text,waf_write_reconciled_at:timestamp with time zone'
              AND type_check.expression = '(target_resource_type = ANY (ARRAY[''AppService''::text, ''VirtualMachine''::text, ''ApplicationGateway''::text]))'
                THEN CASE WHEN type_check.convalidated THEN '008' ELSE '008_unvalidated' END
            ELSE 'unrecognized'
        END
        ELSE 'unrecognized'
    END AS detected_version
    FROM profile p
    CROSS JOIN operation_columns cols
    LEFT JOIN operation_constraints type_check ON type_check.conname = 'operations_target_resource_type_check'
    LEFT JOIN operation_constraints json_check ON json_check.conname = 'operations_baseline_state_check'
)
SELECT current_database() AS application_database, detected_version, baseline_profile,
       CASE detected_version
           WHEN 'not_application_database' THEN 'connect_to_application_database'
           WHEN 'unrecognized' THEN 'investigate_schema_before_upgrade'
           WHEN 'empty' THEN 'initialize_with_upgrade_to_current'
           WHEN '008' THEN 'no_schema_upgrade_needed'
           ELSE CASE WHEN baseline_profile = 'legacy_completed_at_not_null'
               THEN 'review_legacy_profile_before_upgrade'
               WHEN detected_version = '008_unvalidated' THEN 'finish_008_constraint_validation'
               ELSE 'upgrade_to_current_supported_shape' END
       END AS next_step
FROM observed;

COMMIT;