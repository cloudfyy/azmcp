#Requires -Version 7

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$scripts = [ordered]@{
    ControlPlane = Join-Path $root 'scripts\Deploy-InventoryManagementGroupControlPlane.ps1'
    Reader = Join-Path $root 'scripts\Deploy-InventoryManagementGroupReader.ps1'
    Publish = Join-Path $root 'scripts\Deploy-InventoryRunbook.ps1'
    Validate = Join-Path $root 'scripts\Invoke-InventoryManagementGroupRunbook.ps1'
}

foreach ($entry in $scripts.GetEnumerator()) {
    if (-not (Test-Path -LiteralPath $entry.Value -PathType Leaf)) {
        throw "$($entry.Key) script was not found: $($entry.Value)"
    }
    $tokens = $null
    $errors = $null
    [void] [System.Management.Automation.Language.Parser]::ParseFile(
        $entry.Value, [ref] $tokens, [ref] $errors)
    if ($errors.Count -gt 0) {
        throw "$($entry.Key) script has $($errors.Count) PowerShell parse error(s)."
    }
}

$controlSource = Get-Content -LiteralPath $scripts.ControlPlane -Raw
$controlWhatIf = $controlSource.IndexOf("@('deployment', 'sub', 'what-if')", [StringComparison]::Ordinal)
$controlApplyGate = $controlSource.IndexOf('if (-not $Apply)', [StringComparison]::Ordinal)
$controlCreate = $controlSource.IndexOf("@('deployment', 'sub', 'create')", [StringComparison]::Ordinal)
if ($controlWhatIf -lt 0 -or $controlApplyGate -le $controlWhatIf -or $controlCreate -le $controlApplyGate) {
    throw 'The control-plane script must run what-if before its explicit Apply gate and deployment.'
}
if (-not $controlSource.Contains('enableScannerSchedule=', [StringComparison]::Ordinal) -or
    -not $controlSource.Contains('scanManagementGroupIds=', [StringComparison]::Ordinal)) {
    throw 'The control-plane script does not explicitly control management-group scope and schedule state.'
}

$readerSource = Get-Content -LiteralPath $scripts.Reader -Raw
$readerWhatIf = $readerSource.IndexOf("@('deployment', 'mg', 'what-if')", [StringComparison]::Ordinal)
$readerApplyGate = $readerSource.IndexOf('if (-not $Apply)', [StringComparison]::Ordinal)
$readerCreate = $readerSource.IndexOf("@('deployment', 'mg', 'create')", [StringComparison]::Ordinal)
if ($readerWhatIf -lt 0 -or $readerApplyGate -le $readerWhatIf -or $readerCreate -le $readerApplyGate) {
    throw 'The Reader script must run what-if before its explicit Apply gate and deployment.'
}
foreach ($required in @(
        'Tenant Root management group assignment is prohibited.',
        '/providers/Microsoft.Authorization/roleDefinitions/acdd72a7-3385-48ef-bd42-f606fba81ae7',
        'Expected one exact management-group Reader assignment'
    )) {
    if (-not $readerSource.Contains($required, [StringComparison]::Ordinal)) {
        throw "The Reader script is missing safety contract '$required'."
    }
}

$validationSource = Get-Content -LiteralPath $scripts.Validate -Raw
foreach ($required in @(
        '[int] $DnsParallelism = 12',
        '[int] $MaxHostNames = 50000',
        'SkipDatabasePublish = (-not [bool] $Publish).ToString()',
        'ArmEndpoint = $ArmEndpoint',
        'completed without verified subscription coverage',
        'ExpectedSubscriptions = [int] $coverage.Value.expected',
        'VisibleSubscriptions = [int] $coverage.Value.visible',
        "if (`$Publish -and [string]::IsNullOrWhiteSpace(`$PostgresHost))"
    )) {
    if (-not $validationSource.Contains($required, [StringComparison]::Ordinal)) {
        throw "The validation script is missing safety contract '$required'."
    }
}
foreach ($prohibited in @('SubscriptionIds', 'scanSubscriptionIds')) {
    foreach ($entry in @($scripts.ControlPlane, $scripts.Reader, $scripts.Validate)) {
        if ((Get-Content -LiteralPath $entry -Raw).Contains($prohibited, [StringComparison]::Ordinal)) {
            throw "Management-group script '$entry' contains prohibited subscription input '$prohibited'."
        }
    }
}

function Test-InventoryPublicationAndStreams {
    $fixtureSource = Get-Content (Join-Path $root 'infra/runbooks/Scan-AzurePublicInventory.ps1') -Raw
    $fixtureAccount = '/subscriptions/00000000-0000-0000-0000-000000000001/resourceGroups/rg/providers/Microsoft.Automation/automationAccounts/aa'
    $fixtureState = @{ Scenario = ''; Puts = 0; DetailReads = 0 }
    $fixtureParams = @{
        AutomationAccountResourceId = $fixtureAccount
        ManagementGroupIds = 'lab'
        IdentityName = 'fixture-identity'
        ArmEndpoint = 'https://offline.invalid/'
        PostgresHost = 'database.invalid'
        Publish = $true
        Confirm = $false
    }
    function az {
        $global:LASTEXITCODE = 0
        'offline-placeholder-not-an-access-token'
    }
    function Invoke-RestMethod {
        param($Method, $Uri, $Headers, $MaximumRedirection, $ContentType, $Body)
        if ($MaximumRedirection -ne 0 -or ([uri] $Uri).Host -cne 'offline.invalid') {
            throw 'Request left the allowed fixture origin.'
        }
        if ($Uri -like '*/runbooks/ScanAzurePublicInventory/content?*') {
            if ($fixtureState.Scenario -eq 'OldSource') { return 'old runbook without coverage gate' }
            return $fixtureSource
        }
        if ($Method -eq 'Put') {
            $fixtureState.Puts++
            $bodyObject = [Text.Encoding]::UTF8.GetString($Body) | ConvertFrom-Json
            if ($bodyObject.properties.parameters.ArmEndpoint -cne $fixtureParams.ArmEndpoint) {
                throw 'Runbook must receive the explicit cloud endpoint.'
            }
            return
        }
        if ($Uri -match '/streams\?') {
            $nextLink = if ($fixtureState.Scenario -eq 'CrossHost') { 'https://other.invalid/streams' } else { $null }
            return [pscustomobject]@{
                nextLink = $nextLink
                value = @([pscustomobject]@{ properties = [pscustomobject]@{ jobStreamId = 'sample-id'; streamType = 'Output' } })
            }
        }
        if ($Uri -match '/streams/sample-id\?') {
            $fixtureState.DetailReads++
            return [pscustomobject]@{ properties = [pscustomobject]@{
                    streamText = '{"managementGroups":["lab"],"subscriptionCoverage":{"expected":2,"visible":2},"hostNames":0,"mappings":0,"uniqueIps":0,"generationId":"test"}'
                } }
        }
        return [pscustomobject]@{ properties = [pscustomobject]@{ status = 'Completed' } }
    }

    $fixtureState.Scenario = 'OldSource'
    $caught = $null
    try { $null = & $scripts.Validate @fixtureParams }
    catch { $caught = $_.Exception.Message }
    if ($caught -notlike '*published Runbook differs*' -or $fixtureState.Puts -ne 0) {
        throw "Old deployed source must not submit a publish job: $caught"
    }
    $fixtureState.Scenario = 'CurrentSource'
    $result = & $scripts.Validate @fixtureParams
    if ($fixtureState.Puts -ne 1 -or $fixtureState.DetailReads -ne 1 -or
        $result.ExpectedSubscriptions -ne 2 -or $result.VisibleSubscriptions -ne 2) {
        throw 'Expected current published source, supported job stream shape and verified coverage result.'
    }
    $fixtureState.Scenario = 'CrossHost'
    $caught = $null
    try { $null = & $scripts.Validate @fixtureParams }
    catch { $caught = $_.Exception.Message }
    if ($caught -notlike '*invalid or repeated stream continuation*' -or $fixtureState.Puts -ne 2) {
        throw "Cross-host continuation was not rejected before sending the next request: $caught"
    }
    Write-Output 'Inventory publication preflight and Automation stream tests passed (3 cases).'
}

Test-InventoryPublicationAndStreams

Write-Output 'Inventory management-group deployment script tests passed.'
