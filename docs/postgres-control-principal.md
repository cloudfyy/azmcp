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

1. In `postgres`, edit and run
   [`create-project-principals.sql`](../infra/postgres/create-project-principals.sql), using
   the two role names and corresponding managed-identity object IDs from step 1. It creates two
   non-admin Entra service roles using Azure's five-argument
   [`pgaadauth_create_principal_with_oid`](https://learn.microsoft.com/en-us/azure/postgresql/security/security-manage-entra-users#create-a-role-by-using-the-microsoft-entra-id-object-identifier).
   Existing role names cause an error rather than silently trusting a potentially wrong identity.
2. Switch to the application database. Edit and run
   [`initialize-project.sql`](../infra/postgres/initialize-project.sql), setting the exact
   database and role names. It creates the schema through `006` and both sets of grants in one
   transaction. Existing project schemas cause an error; this baseline is for a fresh or cleaned
   database, not for upgrading an existing deployment.
3. In the same application database, apply
   [`007-vm-isolation-baseline.sql`](../infra/postgres/007-vm-isolation-baseline.sql) for VM
   isolation support.
4. Before deploying the WAF-capable isolation worker, even with the WAF tool disabled, apply
   [`008-application-gateway-waf.sql`](../infra/postgres/008-application-gateway-waf.sql) after `007`.
   Follow the [WAF rollout and acceptance guide](application-gateway-waf-isolation.md).

No seed data is required. The baseline replaces migrations `000`–`006` and their separate
grants. An existing database already migrated through `006` does not need the baseline or a
reset; apply `007` if needed. For an older database, use the historical migrations from the
appropriate repository revision to reach `006` before applying `007`, or follow the optional
destructive cleanup above only after assessing and backing up its data.

## 4. Verify

In `postgres`, repeat the [role lookup](#look-up-existing-role-names) to verify both role
names and object IDs. Include `p.is_mfa` in the `SELECT` list to check that it is `0` for
both roles.

In the application database, check that six empty tables exist:

```sql
SELECT table_schema, table_name
FROM information_schema.tables
WHERE table_schema IN ('inventory', 'isolation') AND table_type = 'BASE TABLE'
ORDER BY table_schema, table_name;
```

Expected: `inventory.generations`, `inventory.mappings`, `inventory.scan_log`,
`isolation.operations`, `isolation.service_logs`, `isolation.notifications`.

Verify migration `007` and effective privileges, replacing both role placeholders:

```sql
SELECT column_name
FROM information_schema.columns
WHERE table_schema = 'isolation' AND table_name = 'operations'
  AND column_name IN ('target_resource_type', 'baseline_state')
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

Both column names should be returned. All privilege checks should be true except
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
