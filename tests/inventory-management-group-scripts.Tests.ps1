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

Write-Output 'Inventory management-group deployment script tests passed.'
