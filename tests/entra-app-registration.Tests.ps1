#Requires -Version 7

$ErrorActionPreference = 'Stop'

$scriptPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\Configure-McpEntraServerApp.ps1'
$tokens = $null
$errors = $null
[void] [System.Management.Automation.Language.Parser]::ParseFile(
    $scriptPath, [ref] $tokens, [ref] $errors)
if ($errors.Count -gt 0) {
    throw "$scriptPath has $($errors.Count) PowerShell parse error(s)."
}

$source = Get-Content -LiteralPath $scriptPath -Raw
foreach ($value in @(
        'Mcp.Tools.Basic',
        'Mcp.Tools.Isolate',
        'Mcp.Tools.Basic.All',
        'Mcp.Tools.Isolate.All',
        'Mcp.Tools.ReadWrite',
        'Mcp.Tools.ReadWrite.All',
        'AZMCP_ENTRA_SERVER_CLIENT_ID',
        'microsoftGraphResourceId',
        '--body',
        'aebc6443-996d-45c2-90f0-388ff96faa56',
        'preAuthorizedApplications'
    )) {
    if (-not $source.Contains($value, [StringComparison]::Ordinal)) {
        throw "The Entra server script is missing '$value'."
    }
}

Write-Output 'MCP Entra server application tests passed.'
