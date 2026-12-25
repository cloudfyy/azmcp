# Initialize the PostgreSQL database

For a Chinese, task-oriented procedure covering fresh initialization, migration `007`, destructive
cleanup, verification, and rebuild, see
[PostgreSQL 初始化与清理指南](postgres-initialization-cleanup.zh-CN.md).

The Bicep deployment creates the server, application database and Entra administrator, but does
not create application tables or managed-identity database roles. These instructions create empty
tables and separate least-privilege roles for the App Service and Automation scanner.

Run SQL in a PostgreSQL query editor as the configured **Entra administrator**. Verify the
connection's database before each script; `postgres` and the application database (normally
`inventory`) are different databases. Run each entire script, not only a selected block. If a
script fails, stop; if necessary execute `ROLLBACK;` before retrying.

## 1. Find the deployment values

In PowerShell, replace the placeholders and use the same deployment name used for Bicep:

```powershell
$SubscriptionId = '<subscription-id>'
$ControlPlaneDeploymentName = 'azmcp-control-plane'
az cloud set --name AzureChinaCloud
az login --tenant '<tenant-id>'
az account set --subscription $SubscriptionId
$deployment = az deployment sub show --subscription $SubscriptionId `
  --name $ControlPlaneDeploymentName --output json | ConvertFrom-Json
$outputs = $deployment.properties.outputs
$scannerRole = $deployment.properties.parameters.scannerPostgresPrincipalName.value
if ([string]::IsNullOrWhiteSpace($scannerRole)) {
    $scannerRole = ($outputs.automationAccountResourceId.value -split '/')[-1]
}
[PSCustomObject]@{
    PostgresHost = $outputs.postgresHost.value
    ApplicationDatabase = $outputs.postgresDatabaseName.value
    ControlRole = $outputs.postgresPrincipalName.value
    ControlObjectId = $outputs.webAppPrincipalId.value
    ScannerRole = $scannerRole
    ScannerObjectId = $outputs.scannerIdentityPrincipalId.value
}
```

Confirm the values against the actual deployment and runbook schedule, particularly if
`scannerPostgresPrincipalName` was overridden or the Automation Account was reused. The two
roles must be distinct, dedicated to this project, and match the application's configured
`Isolation__PostgresUsername` and the scanner's `IdentityName` respectively. The object IDs
are managed-identity **object IDs**, not application/client IDs.

### Look up existing role names

As the Entra administrator, connect to `postgres` and run this read-only query. It assigns
column aliases by position rather than relying on the names returned by Azure.

```sql
SELECT p.db_role AS role_name,
       p.entra_object_id AS managed_identity_object_id
FROM pg_catalog.pgaadauth_list_principals(false)
    AS p(db_role, principal_type, entra_object_id, tenant_id, is_mfa, is_admin)
WHERE p.principal_type = 'service'
  AND p.is_admin = 0
ORDER BY role_name;
```

Match `managed_identity_object_id` to the deployment outputs, not to the result order:

| Deployment output | Set this SQL parameter to the matching `role_name` |
| --- | --- |
| `webAppPrincipalId` | `azmcp.control_role` |
| `scannerIdentityPrincipalId` | `azmcp.scanner_role` |

This query lists only existing non-admin Entra service roles. For roles not yet created, use
`ControlRole` and `ScannerRole` from the deployment values above; do not substitute other roles.

## 2. Optional: clean up a previous attempt

For a truly fresh test environment, prefer a separate empty application database. This leaves the
old database available for rollback. Reuse the two existing, verified dedicated Entra roles when
appropriate; they are server-wide and deleting a database does not require deleting the roles.
Stop or redirect all writers before switching databases. A fresh database does not inherit old
inventory generations or isolation records; publish a new verified inventory before relying on IP
or hostname lookup. Dropping the existing database is not required for `008`.

**Destructive:** stop the application and scanner, verify backups, and review dependencies
first. These steps remove all data in the six project tables in both databases. They use
`RESTRICT`, not `CASCADE`: external dependencies or additional objects in the project schemas
cause an error and roll back that database's cleanup. Investigate them before retrying.
PostgreSQL system objects, unrelated schemas, Bicep resources, and Azure role assignments are
not removed.

The two database cleanup runs can be done in either order. The recommended sequence is:

1. **Start in the application database (`inventory` by default).** Connect to it and confirm
   the database name with `SELECT current_database();`. In
   [`reset-project.sql`](../infra/postgres/reset-project.sql), set `azmcp.expected_database`
   to `'inventory'` (or your configured application database name), fill in both dedicated role
   names, and run the entire script.
2. **Then switch the connection to `postgres`.** Confirm `SELECT current_database();` returns
   `postgres`, change only `azmcp.expected_database` to `'postgres'`, and run the same script
   again. Keep both role names unchanged.
3. **After both runs succeed**, edit the two role names and corresponding managed-identity object IDs in
   [`reset-project-roles.sql`](../infra/postgres/reset-project-roles.sql) and run it in
   `postgres`. PostgreSQL roles are server-wide, not per database. `DROP ROLE` fails and the
   transaction rolls back if other databases or objects still depend on either role; investigate
   those dependencies instead of using `DROP OWNED` indiscriminately. Existing roles must match
   the specified non-admin Entra service identities.

The cleanup only reverses these project schemas, the two dedicated roles, and their explicit
database `CONNECT` grants in the two databases. It cannot undo arbitrary changes from unrelated
scripts or guarantee an identical database-wide ACL, and does not recreate either database.
Never use an administrator role or a role shared by another application as a project role.

## 3. Create identities and initialize

### Check the current version without changing the database

In a new session connected to the **application database**, open and execute
[`check-schema-version.sql`](../infra/postgres/check-schema-version.sql). No placeholders are required.
With `psql`, use `-X -w -v ON_ERROR_STOP=1 -f` with your verified connection settings. The script
uses a read-only transaction and returns the database name, detected version, baseline profile, and
next step. It reads catalog metadata only and does not apply migrations or read application rows.

| `detected_version` | Meaning |
| --- | --- |
| `empty` | Neither project schema exists; confirm the database name before initialization |
| `006` | Recognized pre-VM baseline; `upgrade-to-current.sql` applies `007` then `008` |
| `007` | VM baseline present; choose catch-up or the numbered `008` migration |
| `008_unvalidated` | WAF schema present, but its type CHECK still needs validation |
| `008` | WAF structure and type CHECK verified by the probe; no schema migration needed |
| `unrecognized` | Partial, older or unexpected structure; investigate, do not reset or force |
| `not_application_database` | Connected to `postgres` or a template database; switch to the actual application database |

The `legacy_completed_at_not_null` profile recognizes the documented old inventory column shape.
Before upgrading it with catch-up, follow the explicit opt-in instructions below. Version detection
is based on structure, not a migration log. It does not verify effective grants, Entra mapping,
all database objects or deployment readiness; complete those checks separately.

### Apply the selected initialization or upgrade route

1. In `postgres`, edit and run
   [`create-project-principals.sql`](../infra/postgres/create-project-principals.sql), using
   the two role names and corresponding managed-identity object IDs from step 1. It creates two
   non-admin Entra service roles using Azure's five-argument
   [`pgaadauth_create_principal_with_oid`](https://learn.microsoft.com/en-us/azure/postgresql/security/security-manage-entra-users#create-a-role-by-using-the-microsoft-entra-id-object-identifier).
   Existing role names cause an error rather than silently trusting a potentially wrong identity.
   If both roles already exist, verify their object IDs and skip creation.
2. Switch to the application database. Verify its server and database name, back up an existing
   database, and fill in `azmcp.expected_database`, `azmcp.control_role`, and `azmcp.scanner_role`
   at the top of [`upgrade-to-current.sql`](../infra/postgres/upgrade-to-current.sql). Execute the
   entire file with one connection as the administrator. It is plain PostgreSQL SQL: no Azure CLI
   or `psql` meta-commands are needed. In a query editor, use script execution that respects its
   explicit `BEGIN`/`COMMIT` statements. With `psql`, use `-X -v ON_ERROR_STOP=1 -f` and the verified
   connection options. Do not add `--single-transaction` or run other schema changes concurrently.

| Detected project schema | What the script does |
| --- | --- |
| No `inventory` or `isolation` schema | Install the `000`–`006` baseline and grants, then upgrade through `008` |
| Recognized `006`, with or without records | Apply `007` and `008`, retaining records |
| Recognized `007` | Apply `008` only |
| `008` installed with an unvalidated type CHECK | Validate the existing CHECK without replacing it |
| Validated `008` | No persistent changes |
| Unknown/partial baseline or mismatched checked columns, constraints, or privileges | Refuse instead of repairing or resetting |

For an audited existing database whose `inventory.generations.completed_at` is `timestamptz NOT NULL`
with no default, use `azmcp.allow_legacy_inventory_completed_at_not_null = 'on'` only after verifying
that this is the exact column-signature difference and confirming the existing inventory schema and
writers. The default is `off`. The flag does not alter that column, create missing inventory CHECKs,
or bypass any other column, operations constraint, or role check. A result of verified `008` describes
the isolation schema migration and its checked privileges, not a full inventory schema repair.
On a verified `007` database, the numbered `008` route is another option: it does not check or alter
`inventory.generations`. Choose and test one route on the restored backup before upgrading the target.

The final row reports the database, detected version, actions, verified version, WAF CHECK validation,
whether the control role can update the WAF reconciliation column, and result. Require `verified_version=008`,
`waf_check_validated=true`, `control_can_update_waf_reconciliation=false`, and `UPGRADED` or `UP_TO_DATE`.
If the validation transaction fails after the installation committed, fix the cause and rerun the same
file; it recognizes `008_unvalidated`. No seed data is required. Tested on a disposable PostgreSQL 17
instance by [`postgres-upgrade.Tests.ps1`](../tests/postgres-upgrade.Tests.ps1).

The historical scripts are still available for staged execution: on a fresh application database,
[`initialize-project.sql`](../infra/postgres/initialize-project.sql) replaces `000`–`006`, followed by
[`007`](../infra/postgres/007-vm-isolation-baseline.sql) and [`008`](../infra/postgres/008-application-gateway-waf.sql).
Choose one route; never replay `007` on an `008` database. If the database is earlier than `006`, consult
the corresponding historical migrations to reach the supported baseline. Keep `008` in place and
follow the [WAF rollout guide](application-gateway-waf-isolation.md) before deploying the current worker,
even if the WAF tool will be disabled.

## 4. Verify

In `postgres`, repeat the [role lookup](#look-up-existing-role-names) to verify both role
names and object IDs. Include `p.is_mfa` in the `SELECT` list to check that it is `0` for
both roles.

In the application database, check that the six project tables exist:

```sql
SELECT table_schema, table_name
FROM information_schema.tables
WHERE table_schema IN ('inventory', 'isolation') AND table_type = 'BASE TABLE'
ORDER BY table_schema, table_name;
```

Expected: `inventory.generations`, `inventory.mappings`, `inventory.scan_log`,
`isolation.operations`, `isolation.service_logs`, `isolation.notifications`.

To independently verify the migration columns and effective privileges, replace both role placeholders:

```sql
SELECT column_name
FROM information_schema.columns
WHERE table_schema = 'isolation' AND table_name = 'operations'
   AND column_name IN ('target_resource_type', 'baseline_state', 'waf_write_reconciled_at')
ORDER BY column_name;

SELECT
    has_table_privilege('<control-role>', 'inventory.mappings', 'SELECT') AS control_reads_inventory,
    has_table_privilege('<control-role>', 'isolation.operations', 'INSERT') AS control_inserts_operations,
    has_column_privilege('<control-role>', 'isolation.operations', 'status', 'UPDATE') AS control_updates_status,
    has_table_privilege('<control-role>', 'isolation.notifications', 'INSERT') AS control_inserts_notifications,
    has_table_privilege('<control-role>', 'isolation.service_logs', 'INSERT') AS control_inserts_logs,
    has_column_privilege('<control-role>', 'isolation.service_logs', 'log_id', 'SELECT') AS control_reads_log_ids,
    has_table_privilege('<control-role>', 'isolation.service_logs', 'SELECT') AS control_reads_logs,
    has_table_privilege('<scanner-role>', 'inventory.generations', 'INSERT') AS scanner_inserts_generations,
    has_table_privilege('<scanner-role>', 'inventory.mappings', 'INSERT') AS scanner_inserts_mappings,
    has_table_privilege('<scanner-role>', 'inventory.scan_log', 'INSERT') AS scanner_inserts_logs,
    has_schema_privilege('<scanner-role>', 'isolation', 'USAGE') AS scanner_uses_isolation;
```

All three column names should be returned. All privilege checks should be true except
`control_reads_logs` and `scanner_uses_isolation`, which should be false. Unexpected effective
privileges can also come from role membership or `PUBLIC` grants.

If either managed identity is recreated, its object ID can change. Update its PostgreSQL mapping
and grants separately, and restart the App Service after changing its identity or username.
Do not delete an old role until confirming that no active deployment uses it.

## Session settings from the previous guide

The old generated `SELECT set_config(..., false)` only sets variables on **that connection**;
it creates no tables, roles, grants, or persistent database settings. It is harmless in
`postgres`. To inspect them, use the same still-open query session where the SQL was run:

```sql
SELECT current_database(),
       current_setting('azmcp.control_postgres_principal_name', true) AS control_role,
       current_setting('azmcp.control_managed_identity_object_id', true) AS control_object_id,
       current_setting('azmcp.tenant_id', true) AS tenant_id,
       current_setting('azmcp.postgres_database_name', true) AS database_name;
```

To clear them in that session:

```sql
RESET azmcp.control_postgres_principal_name;
RESET azmcp.control_managed_identity_object_id;
RESET azmcp.tenant_id;
RESET azmcp.postgres_database_name;
```

Run the inspection query again; custom settings can show an empty string after `RESET` rather
than `NULL`. Closing that connection also discards them. If a database switch opened a new
connection, inspect/reset the original connection separately. The cleanup scripts do not need
these old settings.
