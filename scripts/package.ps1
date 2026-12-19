[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $Destination,

    [string] $Source
)

$ErrorActionPreference = 'Stop'

if (-not $Source) {
    if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'azmcp-quar.exe') -PathType Leaf) {
        $Source = $PSScriptRoot
    }
    else {
        $Source = Join-Path $PSScriptRoot '..\.work\publish'
    }
}

$sourcePath = (Resolve-Path -LiteralPath $Source).ProviderPath
$destinationPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
if (-not (Test-Path -LiteralPath $sourcePath -PathType Container)) {
    throw "Source is not a directory: $sourcePath"
}
foreach ($required in @('azmcp-quar.exe', 'appsettings.json')) {
    if (-not (Test-Path -LiteralPath (Join-Path $sourcePath $required) -PathType Leaf)) {
        throw "Publish directory is missing $required`: $sourcePath"
    }
}
if (Test-Path -LiteralPath $destinationPath) {
    throw "Destination already exists; choose a new directory to avoid overwriting files: $destinationPath"
}
$sourcePrefix = $sourcePath.TrimEnd('\') + '\'
if ($destinationPath.StartsWith($sourcePrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Destination must not be inside the publish directory.'
}

New-Item -ItemType Directory -Path $destinationPath -Force | Out-Null
Get-ChildItem -LiteralPath $sourcePath -Force |
    Where-Object { $_.Name -notin @('package.ps1', 'mcp.json', 'mcp.example.json') } |
    Copy-Item -Destination $destinationPath -Recurse

$example = [ordered]@{
    servers = [ordered]@{
        'azmcp-resource-quarantine' = [ordered]@{
            type = 'stdio'
            command = Join-Path $destinationPath 'azmcp-quar.exe'
            args = @('--transport', 'stdio')
        }
    }
}
$examplePath = Join-Path $destinationPath 'mcp.example.json'
$json = $example | ConvertTo-Json -Depth 10
[System.IO.File]::WriteAllText($examplePath, $json + [Environment]::NewLine, [System.Text.UTF8Encoding]::new($false))
Write-Host "Installed server files to $destinationPath"
Write-Host "Client configuration example: $examplePath"
Write-Host 'No MCP client configuration was modified.'
