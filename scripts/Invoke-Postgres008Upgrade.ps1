#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9][a-zA-Z0-9.-]+$')][string]$PostgresHost,
    [ValidateRange(1, 65535)][int]$Port = 5432,
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9_][a-zA-Z0-9_.-]{0,62}$')][string]$Database,
    [Parameter(Mandatory)][ValidatePattern('^[^\p{C}]+$')][string]$AdminUser,
    [Parameter(Mandatory)][string]$SslRootCert,
    [string]$Psql = 'psql',
    [switch]$Apply,
    [ValidateSet('006', '007', '008_unvalidated', '008')][string]$ExpectedVersion = '006',
    [ValidatePattern('^[^\p{C}]+$')][string]$ControlRole,
    [ValidatePattern('^[^\p{C}]+$')][string]$ScannerRole,
    [switch]$MaintenanceConfirmed,
    [switch]$AllowLegacyInventoryCompletedAtNotNull
)

$ErrorActionPreference = 'Stop'
if ($Database -in @('postgres', 'template0', 'template1')) { throw 'Connect to the application database, not a system database.' }
if ($Apply -and (-not $MaintenanceConfirmed -or -not $ControlRole -or -not $ScannerRole -or
    $ControlRole -ceq $ScannerRole -or $AdminUser -cin @($ControlRole, $ScannerRole))) {
    throw 'Apply requires confirmed backup and stopped writers, two distinct project roles, and a separate DBA login.'
}
$rootCert = Get-Item -LiteralPath $SslRootCert
if ($rootCert -isnot [IO.FileInfo] -or $rootCert.Length -eq 0) { throw 'Supply a verified PostgreSQL CA file.' }
$psqlPath = (Get-Command $Psql -CommandType Application).Source
$sqlRoot = Join-Path $PSScriptRoot '../infra/postgres'
$probeFile = Join-Path $sqlRoot 'check-schema-version.sql'

function Invoke-Sql([string]$Sql) {
    $info = [Diagnostics.ProcessStartInfo]::new($psqlPath)
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $utf8 = [Text.UTF8Encoding]::new($false)
    $info.StandardInputEncoding = $utf8
    $info.StandardOutputEncoding = $utf8
    $info.StandardErrorEncoding = $utf8
    # Use only the explicit target and trust settings. Preserve the approved libpq credential source.
    foreach ($key in @($info.Environment.Keys)) {
        if ($key -like 'PG*' -and $key -notin @('PGPASSWORD', 'PGPASSFILE')) { [void]$info.Environment.Remove($key) }
    }
    $info.Environment['PGSSLMODE'] = 'verify-full'
    $info.Environment['PGSSLROOTCERT'] = $rootCert.FullName
    $info.Environment['PGCONNECT_TIMEOUT'] = '10'
    $info.Environment['PGCLIENTENCODING'] = 'UTF8'
    $info.Environment['PGOPTIONS'] = '-c statement_timeout=300000 -c standard_conforming_strings=on'
    foreach ($arg in @('-X', '-w', '-qAt', '-v', 'ON_ERROR_STOP=1', '-h', $PostgresHost, '-p', "$Port", '-d', $Database, '-U', $AdminUser, '-f', '-')) {
        $info.ArgumentList.Add($arg)
    }
    $process = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $inputError = $null
        try {
            $process.StandardInput.Write($Sql)
            $process.StandardInput.Close()
        }
        catch [IO.IOException] { $inputError = $_ }
        if ($inputError) {
            try { $process.StandardInput.Dispose() } catch [IO.IOException] { }
        }
        $process.WaitForExit()
        $errors = $stderr.GetAwaiter().GetResult().Trim()
        if ($process.ExitCode -ne 0) { throw "psql exit $($process.ExitCode). Stop and inspect actual database state before retrying. $errors" }
        if ($inputError) { throw 'psql stdin closed before the SQL was fully delivered; inspect the database before retrying.' }
        $stdout.GetAwaiter().GetResult().Trim()
    }
    finally { $process.Dispose() }
}

function Get-SchemaState {
    $row = (Invoke-Sql ([IO.File]::ReadAllText($probeFile))) -split '\|', 4
    if ($row.Count -ne 4 -or $row[0] -cne $Database -or $row[1] -notmatch '^(006|007|008|008_unvalidated|empty|not_application_database|unrecognized)$') {
        throw 'Unexpected schema probe output; no upgrade allowed.'
    }
    [pscustomobject]@{ Database = $row[0]; SchemaVersion = $row[1]; Profile = $row[2]; NextStep = $row[3] }
}

$state = Get-SchemaState
$state
if (-not $Apply) { return }
if ($state.SchemaVersion -cne $ExpectedVersion -or
    ($state.Profile -ne 'standard' -and -not ($AllowLegacyInventoryCompletedAtNotNull -and $state.Profile -eq 'legacy_completed_at_not_null'))) {
    throw 'Unexpected version or profile. Do not initialize or repair this database with this entry point.'
}
$inFlight = Invoke-Sql @'
BEGIN READ ONLY;
SELECT count(*) FROM isolation.operations
WHERE status IN ('Queued','Running','Verifying','ManualRequired')
   OR (status = 'PendingApproval' AND expires_at > now());
COMMIT;
'@
if ($inFlight -cne '0') { throw "Outstanding or unknown operations: $inFlight. Reconcile before upgrading." }

$migrationFile = Join-Path $sqlRoot 'upgrade-to-current.sql'
$sourceBytes = [IO.File]::ReadAllBytes($migrationFile)
$scriptSha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($sourceBytes))
$migration = [Text.UTF8Encoding]::new($false, $true).GetString($sourceBytes).TrimStart([char]0xFEFF)
$bindings = [ordered]@{
    "SET azmcp.expected_database = '<application-database>';" = $Database
    "SET azmcp.control_role = '<control-role>';" = $ControlRole
    "SET azmcp.scanner_role = '<scanner-role>';" = $ScannerRole
    "SET azmcp.allow_legacy_inventory_completed_at_not_null = 'off';" = $(if ($AllowLegacyInventoryCompletedAtNotNull) { 'on' } else { 'off' })
}
foreach ($binding in $bindings.GetEnumerator()) {
    if ([regex]::Matches($migration, '(?m)^' + [regex]::Escape($binding.Key) + '\r?$').Count -ne 1) { throw 'Unexpected migration placeholder contract.' }
    $replacement = ($binding.Key -split "'", 2)[0] + "'" + $binding.Value.Replace("'", "''") + "';"
    $migration = $migration.Replace($binding.Key, $replacement)
}

$result = (Invoke-Sql $migration) -split '\|'
if ($result.Count -ne 7 -or $result[0] -cne $Database -or $result[1] -cne $ExpectedVersion -or
    $result[3] -cne '008' -or $result[4] -cne 't' -or $result[5] -cne 'f' -or $result[6] -cnotin @('UPGRADED', 'UP_TO_DATE')) {
    throw 'Migration did not return the expected 008 receipt; do not publish the worker.'
}
$verified = Get-SchemaState
if ($verified.SchemaVersion -cne '008' -or $verified.Profile -cne $state.Profile) { throw 'Independent 008 catalog readback failed.' }
[pscustomobject]@{
    Database = $Database; From = $state.SchemaVersion; VerifiedVersion = $verified.SchemaVersion
    Actions = $result[2]; WafCheckValidated = $true; ControlCanUpdateWafReconciliation = $false
    Result = $result[6]; ScriptSha256 = $scriptSha256
}
