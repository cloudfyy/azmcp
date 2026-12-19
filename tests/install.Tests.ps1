$ErrorActionPreference = 'Stop'
$root = Join-Path ([System.IO.Path]::GetTempPath()) ("azmcp-install-test-" + [guid]::NewGuid())
$source = Join-Path $root 'package'
$destination = Join-Path $root 'installed'
$installer = Join-Path $PSScriptRoot '..\scripts\package.ps1'

try {
    New-Item -ItemType Directory -Path $source -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $source 'azmcp-quar.exe') -Value 'test executable'
    Set-Content -LiteralPath (Join-Path $source 'appsettings.json') -Value '{}'
    Set-Content -LiteralPath (Join-Path $source 'extra.txt') -Value 'additional published file'
    Copy-Item -LiteralPath $installer -Destination (Join-Path $source 'package.ps1')
    Set-Content -LiteralPath (Join-Path $source 'mcp.json') -Value '{}'

    & (Join-Path $source 'package.ps1') -Destination $destination
    $config = Get-Content -LiteralPath (Join-Path $destination 'mcp.example.json') -Raw | ConvertFrom-Json
    $server = $config.servers.'azmcp-resource-quarantine'
    if ($server.command -ne (Join-Path $destination 'azmcp-quar.exe') -or
        $server.type -ne 'stdio' -or ($server.args -join ' ') -ne '--transport stdio') {
        throw 'Generated client configuration is incorrect.'
    }
    if (-not (Test-Path -LiteralPath (Join-Path $destination 'extra.txt')) -or
        (Test-Path -LiteralPath (Join-Path $destination 'mcp.json')) -or
        (Test-Path -LiteralPath (Join-Path $destination 'package.ps1'))) {
        throw 'Published files or example configuration were copied incorrectly.'
    }

    $blocked = $false
    try { & $installer -Source $source -Destination $destination }
    catch { $blocked = $_.Exception.Message -like 'Destination already exists*' }
    if (-not $blocked) { throw 'Existing destination should not be overwritten.' }

    $blocked = $false
    try { & $installer -Source $source -Destination (Join-Path $source 'nested') }
    catch { $blocked = $_.Exception.Message -like 'Destination must not be inside*' }
    if (-not $blocked) { throw 'A destination inside the source should be rejected.' }

    Remove-Item -LiteralPath (Join-Path $source 'appsettings.json')
    $blocked = $false
    try { & $installer -Source $source -Destination (Join-Path $root 'missing-settings') }
    catch { $blocked = $_.Exception.Message -like 'Publish directory is missing appsettings.json*' }
    if (-not $blocked) { throw 'A source without appsettings.json should be rejected.' }
    Write-Host 'Installer tests passed.'
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
