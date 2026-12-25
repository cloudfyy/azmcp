# Runs only on a fresh, disposable loopback PostgreSQL instance.
[CmdletBinding()]
param([Parameter(Mandatory)][string] $PostgresBin)

$ErrorActionPreference = 'Stop'
$sqlRoot = Join-Path $PSScriptRoot '../infra/postgres'
$data = Join-Path ([IO.Path]::GetTempPath()) ('azmcp-pg-upgrade-' + [guid]::NewGuid().ToString('N'))
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()
$connection = @('-h', '127.0.0.1', '-p', "$port", '-U', 'upgrade_admin')
$control = 'Lab Control'
$scanner = 'Lab Scanner'
$started = $false
$checks = 0

function Invoke-Sql([string] $Database, [string] $Sql, [string] $FailurePattern) {
    $output = @($Sql | & (Join-Path $PostgresBin 'psql') @connection -X -w -v ON_ERROR_STOP=1 -Atq -d $Database 2>&1)
    $code = $LASTEXITCODE
    $text = $output -join "`n"
    if ($FailurePattern) {
        if ($code -eq 0 -or $text -notmatch $FailurePattern) { throw "Unexpected negative result ($code): $text" }
        return
    }
    if ($code -ne 0) { throw "psql exit ${code}: $text" }
    $output | Where-Object { $_ -is [string] }
}

function Get-Script([string] $Name, [string] $Database) {
    [IO.File]::ReadAllText((Join-Path $sqlRoot $Name)).Replace('<application-database>', $Database).Replace('<control-role>', $control).Replace('<scanner-role>', $scanner)
}

function Get-LegacyInventoryUpgrade([string] $Database) {
    'SET client_min_messages = warning;' + "`n" + (Get-Script 'upgrade-to-current.sql' $Database).Replace(
        "SET azmcp.allow_legacy_inventory_completed_at_not_null = 'off';",
        "SET azmcp.allow_legacy_inventory_completed_at_not_null = 'on';")
}

function Initialize([string] $Database, [int] $Version) {
    Invoke-Sql postgres "CREATE DATABASE $Database;"
    if ($Version -eq 0) { return }
    Invoke-Sql $Database (Get-Script 'initialize-project.sql' $Database)
    if ($Version -ge 7) { Invoke-Sql $Database (Get-Script '007-vm-isolation-baseline.sql' $Database) }
    if ($Version -ge 8) { Invoke-Sql $Database (Get-Script '008-application-gateway-waf.sql' $Database) }
}

function Equal([string] $Name, $Actual, $Expected) {
    if (($Actual -join "`n") -cne ($Expected -join "`n")) { throw "${Name}: expected [$Expected], got [$Actual]" }
    $script:checks++
}

function Upgrade([string] $Database, [string] $Stage, [string] $Actions, [string] $Result = 'UPGRADED') {
    $output = Invoke-Sql $Database (Get-Script 'upgrade-to-current.sql' $Database)
    Equal "Upgrade $Database" $output "$Database|$Stage|$Actions|008|t|f|$Result"
    Write-Output $output
}

function Check-Version([string] $Database, [string] $Version, [string] $Profile, [string] $NextStep) {
    $sql = Get-Script 'check-schema-version.sql' $Database
    # A second statement inside the probe's transaction independently verifies read-only mode.
    $sql = $sql.Replace('COMMIT;', "SELECT current_setting('transaction_read_only');`nCOMMIT;")
    Equal "Read-only version probe $Database ($Version)" (Invoke-Sql $Database $sql) @(
        "$Database|$Version|$Profile|$NextStep", 'on')
}

function Get-OperationCheckId([string] $Database) {
    Invoke-Sql $Database "SELECT oid FROM pg_constraint WHERE conrelid='isolation.operations'::regclass AND conname='operations_target_resource_type_check';"
}

function Get-Schema([string] $Database) {
    $dump = & (Join-Path $PostgresBin 'pg_dump') @connection -w -d $Database --schema-only --schema=inventory --schema=isolation --no-owner
    if ($LASTEXITCODE -ne 0) { throw 'Schema dump failed' }
    $dump | Where-Object { $_ -notmatch '^\\(un)?restrict ' }
}

try {
    $signaturePattern = "(?m)^\s*\('(?:inventory|isolation)\.[a-z_]+', '[^\r\n]+'\)"
    $probeSignatures = [regex]::Matches((Get-Script 'check-schema-version.sql' fresh), $signaturePattern).Value.Trim()
    $upgradeSignatures = [regex]::Matches((Get-Script 'upgrade-to-current.sql' fresh), $signaturePattern).Value.Trim()
    Equal 'Probe has all six baseline signatures' $probeSignatures.Count 6
    Equal 'Probe signatures match upgrade recognition' $probeSignatures $upgradeSignatures
    & (Join-Path $PostgresBin 'initdb') -D $data -U upgrade_admin -A trust --no-locale -E UTF8 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'initdb failed' }
    & (Join-Path $PostgresBin 'pg_ctl') start -D $data -l (Join-Path $data 'postgres.log') -o "-h 127.0.0.1 -p $port" -w -t 20
    if ($LASTEXITCODE -ne 0) { throw 'PostgreSQL start failed' }
    $started = $true
    Equal 'Loopback fixture identity' (Invoke-Sql postgres "SELECT host(inet_server_addr()), inet_server_port(), current_user;") "127.0.0.1|$port|upgrade_admin"
    Invoke-Sql postgres 'CREATE ROLE "Lab Control" NOLOGIN; CREATE ROLE "Lab Scanner" NOLOGIN;'

    Initialize fresh 0
    Initialize canonical 8
    Initialize six_empty 6
    Initialize six_data 6
    Initialize seven 7
    Initialize partial 7
    Check-Version postgres 'not_application_database' 'absent' 'connect_to_application_database'
    Check-Version fresh 'empty' 'absent' 'initialize_with_upgrade_to_current'
    Check-Version six_empty '006' 'standard' 'upgrade_to_current_supported_shape'
    Check-Version seven '007' 'standard' 'upgrade_to_current_supported_shape'
    Check-Version canonical '008' 'standard' 'no_schema_upgrade_needed'
    Upgrade fresh 'empty' 'initialize 000-006 -> 007 -> 008 -> validate 008 CHECK'
    Equal 'Standalone schema equals historical migrations' (Get-Schema fresh) (Get-Schema canonical)
    Upgrade six_empty '006' '007 -> 008 -> validate 008 CHECK'

    $seed = @'
INSERT INTO inventory.generations(generation_id, started_at, completed_at, status)
VALUES ('10000000-0000-0000-0000-000000000001', now(), now(), 'complete');
INSERT INTO isolation.operations(operation_id, inventory_generation_id, actor_id, target, ticket, resource_id, public_network_access_before, site_state_before, baseline_hash, plan_digest, status, expires_at, manual_rollback_steps)
VALUES ('20000000-0000-0000-0000-000000000001', '10000000-0000-0000-0000-000000000001', 'fixture', 'sample', 'LAB', '/sample', 'Enabled', 'Running', repeat('a',64), repeat('b',64), 'Isolated', now()+interval '1 hour', '["preserve"]');
'@
    $legacy = "SELECT to_jsonb(o) - ARRAY['target_resource_type','baseline_state','waf_write_reconciled_at'] FROM isolation.operations o;"
    Invoke-Sql six_data $seed
    $before = Invoke-Sql six_data $legacy
    Upgrade six_data '006' '007 -> 008 -> validate 008 CHECK'
    Equal 'Legacy row preserved' (Invoke-Sql six_data $legacy) $before
    Equal 'Legacy defaults and original inventory retained' (Invoke-Sql six_data 'SELECT target_resource_type,baseline_state,(SELECT count(*) FROM inventory.generations) FROM isolation.operations;') 'AppService|{}|1'

    Initialize legacy_inventory 7
    Invoke-Sql legacy_inventory @'
ALTER TABLE inventory.generations ALTER COLUMN completed_at SET NOT NULL,
    DROP CONSTRAINT inventory_generations_status_check,
    DROP CONSTRAINT inventory_generations_completion_check,
    DROP CONSTRAINT inventory_generations_complete_requires_time_check;
'@
    Invoke-Sql legacy_inventory $seed
    $legacyInventoryState = @'
SELECT a.attnotnull, (SELECT count(*) FROM pg_constraint WHERE conrelid=a.attrelid AND contype='c'),
       (SELECT to_jsonb(g) FROM inventory.generations g)
FROM pg_attribute a WHERE a.attrelid='inventory.generations'::regclass AND a.attname='completed_at';
'@
    $legacyInventoryBefore = Invoke-Sql legacy_inventory $legacyInventoryState
    $legacyOperationsBefore = Invoke-Sql legacy_inventory 'SELECT to_jsonb(o) FROM isolation.operations o;'
    Check-Version legacy_inventory '007' 'legacy_completed_at_not_null' 'review_legacy_profile_before_upgrade'
    $legacyWafColumnCount = "SELECT count(*) FROM pg_attribute WHERE attrelid='isolation.operations'::regclass AND attname='waf_write_reconciled_at';"
    Invoke-Sql legacy_inventory (Get-Script 'upgrade-to-current.sql' legacy_inventory) 'Unrecognized 006 columns in inventory.generations'
    Equal 'Default refusal leaves 007 intact' (Invoke-Sql legacy_inventory $legacyWafColumnCount) '0'
    Invoke-Sql legacy_inventory 'ALTER TABLE inventory.generations ALTER COLUMN completed_at SET DEFAULT now();'
    Check-Version legacy_inventory 'unrecognized' 'unrecognized' 'investigate_schema_before_upgrade'
    Invoke-Sql legacy_inventory (Get-LegacyInventoryUpgrade legacy_inventory) 'Unrecognized 006 columns in inventory.generations'
    Equal 'Opt-in rejects additional column drift before change' (Invoke-Sql legacy_inventory $legacyWafColumnCount) '0'
    Invoke-Sql legacy_inventory 'ALTER TABLE inventory.generations ALTER COLUMN completed_at DROP DEFAULT;'
    Equal 'Opt-in upgrades the observed 007 inventory profile' (Invoke-Sql legacy_inventory (Get-LegacyInventoryUpgrade legacy_inventory)) 'legacy_inventory|007|008 -> validate 008 CHECK|008|t|f|UPGRADED'
    Check-Version legacy_inventory '008' 'legacy_completed_at_not_null' 'no_schema_upgrade_needed'
    Equal 'Opt-in preserves inventory row and constraints' (Invoke-Sql legacy_inventory $legacyInventoryState) $legacyInventoryBefore
    Equal 'Opt-in preserves isolation history' (Invoke-Sql legacy_inventory "SELECT to_jsonb(o) - 'waf_write_reconciled_at' FROM isolation.operations o;") $legacyOperationsBefore
    $legacyCheckId = Get-OperationCheckId legacy_inventory
    Equal 'Opt-in can recheck an already upgraded database' (Invoke-Sql legacy_inventory (Get-LegacyInventoryUpgrade legacy_inventory)) 'legacy_inventory|008|none|008|t|f|UP_TO_DATE'
    Equal 'Opt-in no-op keeps the verified constraint' (Get-OperationCheckId legacy_inventory) $legacyCheckId

    Invoke-Sql seven $seed
    Invoke-Sql seven "UPDATE isolation.operations SET target_resource_type='VirtualMachine', baseline_state='{`"networkDirection`":`"outbound`"}'::jsonb;"
    $vm = Invoke-Sql seven 'SELECT to_jsonb(o) FROM isolation.operations o;'
    Upgrade seven '007' '008 -> validate 008 CHECK'
    Equal 'VM baseline preserved' (Invoke-Sql seven "SELECT to_jsonb(o) - 'waf_write_reconciled_at' FROM isolation.operations o;") $vm
    Invoke-Sql seven "UPDATE isolation.operations SET target_resource_type='ApplicationGateway', waf_write_reconciled_at=NOW();"
    $waf = Invoke-Sql seven 'SELECT to_jsonb(o) FROM isolation.operations o;'
    $oid = Get-OperationCheckId seven
    Upgrade seven '008' 'none' 'UP_TO_DATE'
    Equal 'No-op kept original CHECK OID' (Get-OperationCheckId seven) $oid
    Equal 'No-op kept WAF row' (Invoke-Sql seven 'SELECT to_jsonb(o) FROM isolation.operations o;') $waf

    $installOnly = (Get-Script '008-application-gateway-waf.sql' partial).Split('COMMIT;')[0] + 'COMMIT;'
    Invoke-Sql partial $installOnly
    Check-Version partial '008_unvalidated' 'standard' 'finish_008_constraint_validation'
    $oid = Get-OperationCheckId partial
    Upgrade partial '008_unvalidated' 'validate 008 CHECK'
    Equal 'Validation only preserved constraint' (Get-OperationCheckId partial) $oid
    Equal 'Constraint validated' (Invoke-Sql partial "SELECT convalidated FROM pg_constraint WHERE oid=$oid;") 't'

    Equal 'Control role can read but not release WAF hold' (Invoke-Sql fresh "SELECT has_column_privilege('$control','isolation.operations','waf_write_reconciled_at','SELECT'), has_column_privilege('$control','isolation.operations','waf_write_reconciled_at','UPDATE');") 't|f'
    Invoke-Sql seven "UPDATE isolation.operations SET target_resource_type='Unknown';" 'operations_target_resource_type_check'
    Equal 'Unexpected target rejected without mutation' (Invoke-Sql seven 'SELECT to_jsonb(o) FROM isolation.operations o;') $waf

    Initialize broken 6
    Invoke-Sql broken 'ALTER TABLE isolation.operations ADD COLUMN baseline_state text;'
    Check-Version broken 'unrecognized' 'standard' 'investigate_schema_before_upgrade'
    Invoke-Sql broken (Get-Script 'upgrade-to-current.sql' broken) 'Unrecognized 007/008'
    Equal 'Partial schema refused before change' (Invoke-Sql broken "SELECT column_name FROM information_schema.columns WHERE table_schema='isolation' AND table_name='operations' AND column_name IN ('target_resource_type','baseline_state','waf_write_reconciled_at');") 'baseline_state'
    Initialize bad_acl 7
    Invoke-Sql bad_acl 'GRANT UPDATE ON isolation.operations TO "Lab Control";'
    Invoke-Sql bad_acl (Get-Script 'upgrade-to-current.sql' bad_acl) 'do not match required inventory and isolation privileges'
    Equal 'Invalid privileges refused before change' (Invoke-Sql bad_acl "SELECT count(*) FROM pg_attribute WHERE attrelid='isolation.operations'::regclass AND attname='waf_write_reconciled_at';") '0'
    Initialize wrong_check 6
    Invoke-Sql wrong_check 'ALTER TABLE isolation.operations DROP CONSTRAINT operations_status_check; ALTER TABLE isolation.operations ADD CONSTRAINT operations_status_check CHECK (true);'
    Check-Version wrong_check 'unrecognized' 'standard' 'investigate_schema_before_upgrade'
    Invoke-Sql wrong_check (Get-Script 'upgrade-to-current.sql' wrong_check) 'status CHECK'
    Equal 'Unknown status CHECK refused before change' (Invoke-Sql wrong_check "SELECT count(*) FROM pg_attribute WHERE attrelid='isolation.operations'::regclass AND attname='target_resource_type';") '0'
    Initialize wrong_database 0
    Invoke-Sql wrong_database (Get-Script 'upgrade-to-current.sql' fresh) 'Wrong database'
    Equal 'Wrong application database untouched' (Invoke-Sql wrong_database "SELECT count(*) FROM pg_namespace WHERE nspname IN ('inventory','isolation');") '0'
    Invoke-Sql postgres (Get-Script 'upgrade-to-current.sql' postgres) 'Wrong database'
    Equal 'Wrong database untouched' (Invoke-Sql postgres "SELECT count(*) FROM pg_namespace WHERE nspname IN ('inventory','isolation');") '0'
    Write-Output "POSTGRES_UPGRADE_PASS checks=$checks"
} finally {
    if ($started) {
        & (Join-Path $PostgresBin 'pg_ctl') stop -D $data -m fast -w -t 20
        if ($LASTEXITCODE -ne 0) { throw 'Disposable PostgreSQL did not stop; data directory retained' }
    }
    if (Test-Path -LiteralPath $data) { Remove-Item -LiteralPath $data -Recurse -Force }
}
