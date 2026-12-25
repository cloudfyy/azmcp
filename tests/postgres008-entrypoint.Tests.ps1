#Requires -Version 7.2
[CmdletBinding()]
param([Parameter(Mandatory)][string]$PostgresBin, [Parameter(Mandatory)][string]$OpenSsl)

$ErrorActionPreference = 'Stop'
$data = Join-Path ([IO.Path]::GetTempPath()) ('azmcp-pg008-entrypoint-' + [guid]::NewGuid().ToString('N'))
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()
$admin = 'upgrade_admin'
$psql = Join-Path $PostgresBin 'psql'
$pgCtl = Join-Path $PostgresBin 'pg_ctl'
$entry = Join-Path $PSScriptRoot '../scripts/Invoke-Postgres008Upgrade.ps1'
$source = Join-Path $PSScriptRoot '../infra/postgres/initialize-project.sql'
$started = $false

function Invoke-FixtureSql($database, $sql) {
    $sql | & $psql -X -w -qAt -v ON_ERROR_STOP=1 -h 127.0.0.1 -p $port -U $admin -d $database
    if ($LASTEXITCODE) { throw 'Fixture SQL failed' }
}
function Assert-Rejected($Pattern, [scriptblock]$Action) {
    $message = $null
    try { $null = & $Action } catch { $message = $_.Exception.Message }
    if ($message -notmatch $Pattern) { throw "Unexpected refusal: $message" }
}

try {
    & (Join-Path $PostgresBin 'initdb') -D $data -U $admin -A trust --no-locale -E UTF8 | Out-Null
    if ($LASTEXITCODE) { throw 'Could not initialize the disposable fixture' }
    $cert = Join-Path $data 'server.crt'
    $key = Join-Path $data 'server.key'
    & $OpenSsl req -x509 -newkey rsa:2048 -nodes -days 1 -subj '/CN=localhost' -addext 'subjectAltName=DNS:localhost' -keyout $key -out $cert 2>&1 | Out-Null
    if ($LASTEXITCODE -or -not (Test-Path $cert -PathType Leaf)) { throw 'Could not create a temporary TLS fixture' }
    if (-not $IsWindows) { & chmod 600 $key; if ($LASTEXITCODE) { throw 'Could not set fixture key permissions' } }
    & $pgCtl start -D $data -l (Join-Path $data 'postgres.log') -o "-h 127.0.0.1 -p $port -c ssl=on" -w -t 20
    if ($LASTEXITCODE) { throw 'Could not start disposable PostgreSQL' }
    $started = $true

    Invoke-FixtureSql postgres 'CREATE DATABASE upgrade_fixture;'
    Invoke-FixtureSql postgres 'CREATE ROLE "Lab Control" NOLOGIN; CREATE ROLE "Lab Scanner" NOLOGIN;'
    Invoke-FixtureSql upgrade_fixture ([IO.File]::ReadAllText($source).Replace('<application-database>', 'upgrade_fixture').Replace('<control-role>', 'Lab Control').Replace('<scanner-role>', 'Lab Scanner'))
    $params = @{ PostgresHost = 'localhost'; Port = $port; Database = 'upgrade_fixture'; AdminUser = $admin; SslRootCert = $cert; Psql = $psql }
    $applyParams = @{ Apply = $true; MaintenanceConfirmed = $true; ControlRole = 'Lab Control'; ScannerRole = 'Lab Scanner' }
    Assert-Rejected 'psql exit' { & $entry @params -PostgresHost 127.0.0.1 }
    $probe = & $entry @params
    if ($probe.SchemaVersion -ne '006' -or $probe.Profile -ne 'standard') { throw 'Expected recognized 006 readback' }
    Assert-Rejected 'confirmed backup' { & $entry @params -Apply }
    Assert-Rejected 'Unexpected version' { & $entry @params @applyParams -ExpectedVersion '007' }
    Invoke-FixtureSql upgrade_fixture @'
INSERT INTO isolation.operations(operation_id,actor_id,target,ticket,resource_id,public_network_access_before,site_state_before,baseline_hash,plan_digest,status,expires_at,manual_rollback_steps)
VALUES ('20000000-0000-0000-0000-000000000001','fixture','sample','LAB','/sample','Enabled','Running',repeat('a',64),repeat('b',64),'Queued',now()+interval '1 hour','[]');
'@
    Assert-Rejected 'Outstanding or unknown operations: 1' { & $entry @params @applyParams }
    if ((& $entry @params).SchemaVersion -ne '006') { throw 'Rejected migration changed the schema' }
    Invoke-FixtureSql upgrade_fixture "UPDATE isolation.operations SET status='Cancelled';"
    $result = @(& $entry @params @applyParams)[-1]
    if ($result.VerifiedVersion -ne '008' -or $result.Result -ne 'UPGRADED' -or $result.ControlCanUpdateWafReconciliation -ne $false -or $result.Actions -notmatch '^007 -> 008') { throw 'Unexpected upgrade receipt' }
    if ((Invoke-FixtureSql upgrade_fixture 'SELECT status, target_resource_type, baseline_state FROM isolation.operations;') -cne 'Cancelled|AppService|{}') { throw 'Existing operation did not survive' }
    $again = @(& $entry @params @applyParams -ExpectedVersion '008')[-1]
    if ($again.Result -cne 'UP_TO_DATE') { throw 'Verified 008 was not a no-op' }
    Write-Output 'POSTGRES008_ENTRYPOINT_PASS: TLS hostname, preview, maintenance, mismatch, queue, migration, history, repeat.'
}
finally {
    if ($started) {
        & $pgCtl stop -D $data -m fast -w -t 20
        if ($LASTEXITCODE) { throw 'Fixture did not stop; retaining its data directory' }
    }
    if (Test-Path -LiteralPath $data) { Remove-Item -LiteralPath $data -Recurse -Force }
}
