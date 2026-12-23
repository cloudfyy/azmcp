# Configure the App Service PostgreSQL principal

The `<control-service-principal>` in the isolation SQL migrations is the PostgreSQL role mapped to
the **system-assigned managed identity of the control App Service**.

It is not:

- the MCP Server Entra application Client ID;
- an App Service connection string or password;
- the PostgreSQL Entra administrator;
- the Automation Account identity.

The control App Service uses its managed identity to acquire an Azure Database for PostgreSQL
token and connects with the configured `Isolation__PostgresUsername`.

## Initialize deployment and SQL variables

Run this block once in PowerShell. Replace every `<...>` value once; later commands derive the
Web App name, PostgreSQL principal name, managed-identity object ID, and tenant ID from Azure:

```powershell
$SubscriptionId = '<subscription-id>'
$ResourceGroupName = '<resource-group-name>'
$LoginTenantId = '<tenant-id>'
$ControlPlaneDeploymentName = 'azmcp-control-plane'

az cloud set --name AzureChinaCloud
az login --tenant $LoginTenantId
az account set --subscription $SubscriptionId

$ControlOutputs = az deployment sub show `
  --subscription $SubscriptionId `
  --name $ControlPlaneDeploymentName `
  --query 'properties.outputs' `
  --output json | ConvertFrom-Json

$ControlWebAppName = $ControlOutputs.webAppName.value
$ControlPostgresPrincipalName = $ControlOutputs.postgresPrincipalName.value
$ControlManagedIdentityObjectId = $ControlOutputs.webAppPrincipalId.value
$PostgresDatabaseName = $ControlOutputs.postgresDatabaseName.value
$TenantId = az account show --query tenantId --output tsv

[PSCustomObject]@{
    SubscriptionId = $SubscriptionId
    ResourceGroupName = $ResourceGroupName
    WebAppName = $ControlWebAppName
    PostgreSqlPrincipalName = $ControlPostgresPrincipalName
    ManagedIdentityObjectId = $ControlManagedIdentityObjectId
    TenantId = $TenantId
}
```

Generate the SQL session initialization block from those PowerShell variables:

```powershell
$SqlSessionInitialization = @"
SELECT
    set_config(
        'azmcp.control_postgres_principal_name',
        '$ControlPostgresPrincipalName',
        false
    ) AS control_postgres_principal_name,
    set_config(
        'azmcp.control_managed_identity_object_id',
        '$ControlManagedIdentityObjectId',
        false
    ) AS control_managed_identity_object_id,
    set_config(
        'azmcp.tenant_id',
        '$TenantId',
        false
    ) AS tenant_id,
    set_config(
        'azmcp.postgres_database_name',
        '$PostgresDatabaseName',
        false
    ) AS postgres_database_name;
"@

$SqlSessionInitialization
```

Copy the generated SQL once into the `postgres` query session. After switching to the database
named by `$PostgresDatabaseName`, paste the same initialization SQL again because custom session
settings do not survive a database/connection switch.

In the Bicep template, `postgresPrincipalName` defaults to an empty string. The resolved value is
the final Web App name, whether generated or explicitly set with `mcpWebAppName`:

```text
resolvedPostgresPrincipalName = empty(postgresPrincipalName)
  ? webAppName
  : postgresPrincipalName
```

Verify the identity directly when needed:

```powershell
az webapp identity show `
  --subscription $SubscriptionId `
  --resource-group $ResourceGroupName `
  --name $ControlWebAppName `
  --output json
```

## 1. Create the PostgreSQL Entra role

Connect to the **`postgres` database** as the PostgreSQL Entra administrator, then run. This is a
database switch, not a schema switch:

```sql
SELECT current_database();
```

The result must be exactly `postgres`. If it is `inventory`, the role-creation function is not
available and PostgreSQL returns:

```text
function pg_catalog.pgaadauth_create_principal_with_oid(...) does not exist
```

In VS Code, select the `postgres` database in the connection/database dropdown, or right-click the
`postgres` database under the server and open a new query there. Then run:

```sql
SELECT *
FROM pg_catalog.pgaadauth_create_principal_with_oid(
    current_setting('azmcp.control_postgres_principal_name'),
    current_setting('azmcp.control_managed_identity_object_id'),
    'service',
    false,
    false,
    current_setting('azmcp.tenant_id'),
    false
);
```

Arguments:

| Position | Value | Purpose |
| --- | --- | --- |
| 1 | `current_setting('azmcp.control_postgres_principal_name')` | PostgreSQL role name; must match `Isolation__PostgresUsername`. |
| 2 | `current_setting('azmcp.control_managed_identity_object_id')` | App Service system-managed identity object ID. |
| 3 | `service` | Service principal / managed identity object type. |
| 4 | `false` | Do not make the control role a PostgreSQL administrator. |
| 5 | `false` | Do not enforce the token MFA claim for this service identity. |
| 6 | `current_setting('azmcp.tenant_id')` | Entra tenant ID. |
| 7 | `false` | Validate the service principal rather than skipping validation. |

After the role is created, switch the connection to `$PostgresDatabaseName` before running the
grants in the next section. A role name that changes across deployments requires a new mapping
and grants.

## 2. Apply the minimum grants

For a fresh `inventory` database, run
[`000-inventory-schema.sql`](../infra/postgres/000-inventory-schema.sql) before the isolation
migrations and these grants. This creates the scanner-owned inventory tables, including
`inventory.scan_log`.

Connect to the database named by **`$PostgresDatabaseName`** as the PostgreSQL Entra administrator
and run:

```sql
DO $grants$
DECLARE
    principal_name text := current_setting('azmcp.control_postgres_principal_name');
    database_name text := current_setting('azmcp.postgres_database_name');
BEGIN
    EXECUTE format(
        'GRANT CONNECT ON DATABASE %I TO %I',
        database_name,
        principal_name
    );
    EXECUTE format(
        'GRANT USAGE ON SCHEMA inventory, isolation TO %I',
        principal_name
    );
    EXECUTE format(
        'GRANT SELECT ON inventory.generations, inventory.mappings TO %I',
        principal_name
    );
    EXECUTE format(
        'GRANT SELECT, INSERT ON isolation.operations TO %I',
        principal_name
    );
    EXECUTE format(
        'GRANT UPDATE (
            status, completed_at, outcome,
            queued_at, started_at, verifying_at,
            attempt_count, next_attempt_at, last_error,
            lease_owner, lease_expires_at
        ) ON isolation.operations TO %I',
        principal_name
    );
    EXECUTE format(
        'GRANT INSERT ON isolation.service_logs TO %I',
        principal_name
    );
    EXECUTE format(
        'GRANT SELECT (log_id) ON isolation.service_logs TO %I',
        principal_name
    );
    EXECUTE format(
        'GRANT SELECT, INSERT ON isolation.notifications TO %I',
        principal_name
    );
    EXECUTE format(
        'GRANT UPDATE (
            status, attempt_count, next_attempt_at,
            lease_owner, lease_expires_at, last_error, accepted_at
        ) ON isolation.notifications TO %I',
        principal_name
    );
END
$grants$;
```

These grants intentionally do not provide PostgreSQL administrator privileges, delete permission,
schema DDL permission, or application-level read access to log content. The `SELECT` grant on
`service_logs.log_id` is required by `INSERT ... ON CONFLICT (log_id) DO NOTHING` so the
idempotent log sink can detect a duplicate UUID without reading message, context, or properties
columns.

## 3. Verify

From the `postgres` database, verify the Entra mapping:

```sql
SELECT
    rolname,
    principaltype,
    objectid,
    tenantid,
    ismfa,
    isadmin
FROM pg_catalog.pgaadauth_list_principals(false)
WHERE rolname::text =
    current_setting('azmcp.control_postgres_principal_name');
```

Expected identity values must match the PowerShell variables initialized at the beginning:

```text
rolname:        $ControlPostgresPrincipalName
principaltype:  service
objectid:       $ControlManagedIdentityObjectId
tenantid:       $TenantId
ismfa:          0
isadmin:        0
```

From `$PostgresDatabaseName`, verify the effective privileges:

```sql
SELECT
    has_database_privilege(
        current_setting('azmcp.control_postgres_principal_name'),
        current_setting('azmcp.postgres_database_name'),
        'CONNECT'
    ) AS can_connect,
    has_schema_privilege(
        current_setting('azmcp.control_postgres_principal_name'),
        'inventory',
        'USAGE'
    ) AS inventory_usage,
    has_schema_privilege(
        current_setting('azmcp.control_postgres_principal_name'),
        'isolation',
        'USAGE'
    ) AS isolation_usage,
    has_table_privilege(
        current_setting('azmcp.control_postgres_principal_name'),
        'isolation.operations',
        'SELECT'
    ) AS can_read_operations,
    has_any_column_privilege(
        current_setting('azmcp.control_postgres_principal_name'),
        'isolation.operations',
        'UPDATE'
    ) AS can_update_operations,
    has_table_privilege(
        current_setting('azmcp.control_postgres_principal_name'),
        'isolation.notifications',
        'SELECT'
    ) AS can_read_notifications,
    has_table_privilege(
        current_setting('azmcp.control_postgres_principal_name'),
        'isolation.notifications',
        'INSERT'
    ) AS can_insert_notifications,
    has_any_column_privilege(
        current_setting('azmcp.control_postgres_principal_name'),
        'isolation.notifications',
        'UPDATE'
    ) AS can_update_notifications,
    has_table_privilege(
        current_setting('azmcp.control_postgres_principal_name'),
        'isolation.service_logs',
        'INSERT'
    ) AS can_insert_service_logs,
    has_column_privilege(
        current_setting('azmcp.control_postgres_principal_name'),
        'isolation.service_logs',
        'log_id',
        'SELECT'
    ) AS can_select_log_ids;
```

All returned values should be `true`.

### Verify column-level update grants

Table-level `UPDATE` is intentionally false because the control principal receives updates only on
the columns needed by the workers. In `$PostgresDatabaseName`, verify all allowed update columns
with:

```sql
SELECT
    privilege_check.table_name,
    privilege_check.column_name,
    privilege_check.is_updatable,
    privilege_check.is_selectable,
    privilege_check.is_deletable
FROM (
    SELECT
        'isolation.operations'::text AS table_name,
        column_name,
        has_column_privilege(
            current_setting('azmcp.control_postgres_principal_name'),
            'isolation.operations',
            column_name,
            'UPDATE'
        ) AS is_updatable,
        has_table_privilege(
            current_setting('azmcp.control_postgres_principal_name'),
            'isolation.operations',
            'SELECT'
        ) AS is_selectable,
        has_table_privilege(
            current_setting('azmcp.control_postgres_principal_name'),
            'isolation.operations',
            'DELETE'
        ) AS is_deletable
    FROM unnest(ARRAY[
        'status', 'completed_at', 'outcome', 'queued_at', 'started_at',
        'verifying_at', 'attempt_count', 'next_attempt_at', 'last_error',
        'lease_owner', 'lease_expires_at'
    ]) AS column_name

    UNION ALL

    SELECT
        'isolation.notifications'::text,
        column_name,
        has_column_privilege(
            current_setting('azmcp.control_postgres_principal_name'),
            'isolation.notifications',
            column_name,
            'UPDATE'
        ),
        has_table_privilege(
            current_setting('azmcp.control_postgres_principal_name'),
            'isolation.notifications',
            'SELECT'
        ),
        has_table_privilege(
            current_setting('azmcp.control_postgres_principal_name'),
            'isolation.notifications',
            'DELETE'
        )
    FROM unnest(ARRAY[
        'status', 'attempt_count', 'next_attempt_at', 'lease_owner',
        'lease_expires_at', 'last_error', 'accepted_at'
    ]) AS column_name
) AS privilege_check
ORDER BY
    privilege_check.table_name,
    privilege_check.column_name;
```

Expected result for every row:

```text
is_updatable = true
is_selectable = true
is_deletable = false
```

Also verify the logging boundary in `$PostgresDatabaseName`:

```sql
SELECT
    has_table_privilege(
        current_setting('azmcp.control_postgres_principal_name'),
        'isolation.service_logs',
        'INSERT'
    ) AS can_insert_service_logs,
    has_column_privilege(
        current_setting('azmcp.control_postgres_principal_name'),
        'isolation.service_logs',
        'log_id',
        'SELECT'
    ) AS can_select_log_ids,
    has_table_privilege(
        current_setting('azmcp.control_postgres_principal_name'),
        'isolation.service_logs',
        'SELECT'
    ) AS can_read_service_logs,
    has_table_privilege(
        current_setting('azmcp.control_postgres_principal_name'),
        'isolation.service_logs',
        'DELETE'
    ) AS can_delete_service_logs;
```

Expected result:

```text
can_insert_service_logs = true
can_select_log_ids      = true
can_read_service_logs   = false
can_delete_service_logs = false
```

## Redeployment considerations

The control App Service and its system-assigned identity should normally retain the same resource
ID and principal object ID during in-place Bicep deployments. If the Web App is deleted and
recreated, the identity or generated Web App name can change.

After any recreation:

1. Read `webAppName`, `webAppPrincipalId`, and `postgresPrincipalName` from the deployment outputs.
2. Create or update the PostgreSQL principal mapping in `postgres`.
3. Apply the grants in `$PostgresDatabaseName`.
4. Restart the App Service after changing the principal mapping or username.
5. Revoke obsolete roles only after confirming no active deployment or job uses them.

Do not substitute the MCP server Entra application Client ID for the managed identity. That
application authenticates MCP callers and is separate from the App Service identity used for Azure
and PostgreSQL operations.
