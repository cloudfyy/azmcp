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

## Determine the principal name

In the Bicep template, `postgresPrincipalName` defaults to an empty string. The resolved value is
therefore the generated Web App name:

```text
resolvedPostgresPrincipalName = empty(postgresPrincipalName)
  ? webAppName
  : postgresPrincipalName
```

For the current deployment:

```text
Web App name:                    app-azmcp-test-libspl3jj7
PostgreSQL role name:            app-azmcp-test-libspl3jj7
Managed identity object ID:      7c50f9b8-95a7-4569-a535-fa5f0d7a5988
Tenant ID:                       e8c0f7f4-ac60-41d9-84e5-947027d21034
```

For a new deployment, obtain the values instead of hardcoding the current names:

```powershell
$deploymentName = 'azmcp-control-plane'
$subscriptionId = '4157b2d1-e1d0-4c44-8ef3-2bcda2f98d56'

$outputs = az deployment sub show `
  --subscription $subscriptionId `
  --name $deploymentName `
  --query 'properties.outputs' `
  --output json | ConvertFrom-Json

$principalName = $outputs.postgresPrincipalName.value
$principalObjectId = $outputs.webAppPrincipalId.value
$webAppName = $outputs.webAppName.value
$tenantId = az account show --query tenantId --output tsv

[PSCustomObject]@{
    WebAppName = $webAppName
    PostgreSqlPrincipalName = $principalName
    ManagedIdentityObjectId = $principalObjectId
    TenantId = $tenantId
}
```

Verify the identity directly when needed:

```powershell
az webapp identity show `
  --subscription '4157b2d1-e1d0-4c44-8ef3-2bcda2f98d56' `
  --resource-group 'pgsqltest' `
  --name 'app-azmcp-test-libspl3jj7' `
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
    'app-azmcp-test-libspl3jj7',
    '7c50f9b8-95a7-4569-a535-fa5f0d7a5988',
    'service',
    false,
    false,
    'e8c0f7f4-ac60-41d9-84e5-947027d21034',
    false
);
```

Arguments:

| Position | Value | Purpose |
| --- | --- | --- |
| 1 | `app-azmcp-test-libspl3jj7` | PostgreSQL role name; must match `Isolation__PostgresUsername`. |
| 2 | `7c50f9b8-95a7-4569-a535-fa5f0d7a5988` | App Service system-managed identity object ID. |
| 3 | `service` | Service principal / managed identity object type. |
| 4 | `false` | Do not make the control role a PostgreSQL administrator. |
| 5 | `false` | Do not enforce the token MFA claim for this service identity. |
| 6 | `e8c0f7f4-ac60-41d9-84e5-947027d21034` | Entra tenant ID. |
| 7 | `false` | Validate the service principal rather than skipping validation. |

After the role is created, switch the connection to `inventory` before running the grants in the
next section. A role name that changes across deployments requires a new mapping and grants.

## 2. Apply the minimum grants

Connect to the **`inventory` database** as the PostgreSQL Entra administrator and run:

```sql
GRANT CONNECT ON DATABASE inventory
    TO "app-azmcp-test-libspl3jj7";

GRANT USAGE ON SCHEMA inventory, isolation
    TO "app-azmcp-test-libspl3jj7";

GRANT SELECT ON inventory.generations, inventory.mappings
    TO "app-azmcp-test-libspl3jj7";

GRANT SELECT, INSERT ON isolation.operations
    TO "app-azmcp-test-libspl3jj7";

GRANT UPDATE (
    status, completed_at, outcome,
    queued_at, started_at, verifying_at,
    attempt_count, next_attempt_at, last_error,
    lease_owner, lease_expires_at
) ON isolation.operations
    TO "app-azmcp-test-libspl3jj7";

GRANT INSERT ON isolation.service_logs
    TO "app-azmcp-test-libspl3jj7";

GRANT SELECT, INSERT ON isolation.notifications
    TO "app-azmcp-test-libspl3jj7";

GRANT UPDATE (
    status, attempt_count, next_attempt_at,
    lease_owner, lease_expires_at, last_error, accepted_at
) ON isolation.notifications
    TO "app-azmcp-test-libspl3jj7";
```

These grants intentionally do not provide PostgreSQL administrator privileges, delete permission,
schema DDL permission, or application-level read access to `isolation.service_logs`.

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
WHERE rolname = 'app-azmcp-test-libspl3jj7';
```

Expected identity:

```text
rolname:        app-azmcp-test-libspl3jj7
principaltype:  service
objectid:       7c50f9b8-95a7-4569-a535-fa5f0d7a5988
tenantid:       e8c0f7f4-ac60-41d9-84e5-947027d21034
ismfa:          0
isadmin:        0
```

From `inventory`, verify the effective privileges:

```sql
SELECT
    has_database_privilege(
        'app-azmcp-test-libspl3jj7',
        'inventory',
        'CONNECT'
    ) AS can_connect,
    has_schema_privilege(
        'app-azmcp-test-libspl3jj7',
        'inventory',
        'USAGE'
    ) AS inventory_usage,
    has_schema_privilege(
        'app-azmcp-test-libspl3jj7',
        'isolation',
        'USAGE'
    ) AS isolation_usage,
    has_table_privilege(
        'app-azmcp-test-libspl3jj7',
        'isolation.operations',
        'SELECT'
    ) AS can_read_operations,
    has_any_column_privilege(
        'app-azmcp-test-libspl3jj7',
        'isolation.operations',
        'UPDATE'
    ) AS can_update_operations,
    has_table_privilege(
        'app-azmcp-test-libspl3jj7',
        'isolation.notifications',
        'SELECT'
    ) AS can_read_notifications,
    has_table_privilege(
        'app-azmcp-test-libspl3jj7',
        'isolation.notifications',
        'INSERT'
    ) AS can_insert_notifications,
    has_any_column_privilege(
        'app-azmcp-test-libspl3jj7',
        'isolation.notifications',
        'UPDATE'
    ) AS can_update_notifications,
    has_table_privilege(
        'app-azmcp-test-libspl3jj7',
        'isolation.service_logs',
        'INSERT'
    ) AS can_insert_service_logs;
```

All returned values should be `true`.

### Verify column-level update grants

Table-level `UPDATE` is intentionally false because the control principal receives updates only on
the columns needed by the workers. In `inventory`, verify all allowed update columns with:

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
            'app-azmcp-test-libspl3jj7',
            'isolation.operations',
            column_name,
            'UPDATE'
        ) AS is_updatable,
        has_table_privilege(
            'app-azmcp-test-libspl3jj7',
            'isolation.operations',
            'SELECT'
        ) AS is_selectable,
        has_table_privilege(
            'app-azmcp-test-libspl3jj7',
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
            'app-azmcp-test-libspl3jj7',
            'isolation.notifications',
            column_name,
            'UPDATE'
        ),
        has_table_privilege(
            'app-azmcp-test-libspl3jj7',
            'isolation.notifications',
            'SELECT'
        ),
        has_table_privilege(
            'app-azmcp-test-libspl3jj7',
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

Also verify the logging boundary in `inventory`:

```sql
SELECT
    has_table_privilege(
        'app-azmcp-test-libspl3jj7',
        'isolation.service_logs',
        'INSERT'
    ) AS can_insert_service_logs,
    has_table_privilege(
        'app-azmcp-test-libspl3jj7',
        'isolation.service_logs',
        'SELECT'
    ) AS can_read_service_logs,
    has_table_privilege(
        'app-azmcp-test-libspl3jj7',
        'isolation.service_logs',
        'DELETE'
    ) AS can_delete_service_logs;
```

Expected result:

```text
can_insert_service_logs = true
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
3. Apply the grants in `inventory`.
4. Restart the App Service after changing the principal mapping or username.
5. Revoke obsolete roles only after confirming no active deployment or job uses them.

Do not substitute the MCP server Entra application Client ID for the managed identity. That
application authenticates MCP callers and is separate from the App Service identity used for Azure
and PostgreSQL operations.
