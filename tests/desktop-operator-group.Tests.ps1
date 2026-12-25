#Requires -Version 7.2
$ErrorActionPreference = 'Stop'
$entry = Join-Path $PSScriptRoot '../scripts/Set-McpDesktopOperatorGroup.ps1'
$tenant = '11111111-0000-0000-0000-000000000001'
$client = '11111111-0000-0000-0000-000000000002'
$fixtureApi = '11111111-0000-0000-0000-000000000003'
$fixtureGroup = '11111111-0000-0000-0000-000000000004'
$sp = '11111111-0000-0000-0000-000000000005'
$resource = '11111111-0000-0000-0000-000000000006'
$basic = '11111111-0000-0000-0000-000000000007'
$isolate = '11111111-0000-0000-0000-000000000008'
$user = '11111111-0000-0000-0000-000000000009'
$operatorScopes = 'Mcp.Tools.Basic Mcp.Tools.Isolate'
$params = @{ TenantId = $tenant; DesktopClientId = $client; ApiClientId = $fixtureApi; GroupObjectId = $fixtureGroup }
$state = @{ Assignments = @(); Grants = @(); Writes = [Collections.Generic.List[string]]::new(); MemberId = $user; RequireAssignment = $true; ExtraPermission = $false }

function Get-AzContext { param([switch]$ListAvailable) @{ Name = '21V'; Environment = @{ Name = 'AzureChinaCloud' }; Tenant = @{ Id = $tenant } } }
function Get-AzAccessToken { param($ResourceUrl, $DefaultProfile) @{ Token = ConvertTo-SecureString 'offline-fixture' -AsPlainText -Force } }
function Invoke-RestMethod {
    param($Uri, $Method, $Authentication, $Token, $TimeoutSec, $MaximumRetryCount, $MaximumRedirection, $ContentType, $Body)
    if (-not $Uri.StartsWith('https://microsoftgraph.chinacloudapi.cn/v1.0/') -or $MaximumRetryCount -ne 0 -or $MaximumRedirection -ne 0) { throw 'Unexpected Graph origin or retry settings' }
    $path = ($Uri -split '/v1.0/', 2)[1]
    if ($Method -eq 'Post') {
        $data = ConvertFrom-Json -AsHashtable $Body
        $state.Writes.Add($path)
        if ($path -eq "servicePrincipals/$sp/appRoleAssignedTo") {
            if ($data.principalId -ne $fixtureGroup -or $data.resourceId -ne $sp -or $data.appRoleId -ne [guid]::Empty.ToString()) { throw 'Wrong group assignment request' }
            $data.id = 'group-assignment'; $data.principalType = 'Group'; $state.Assignments = @($data)
            return $data
        }
        if ($path -eq 'oauth2PermissionGrants') {
            if ($state.Assignments.Count -ne 1 -or $data.consentType -ne 'AllPrincipals' -or $data.clientId -ne $sp -or $data.resourceId -ne $resource -or $data.Contains('principalId') -or $data.scope -cne $operatorScopes) { throw 'Wrong consent request' }
            $data.id = 'delegated-consent'; $data.principalId = $null; $state.Grants = @($data)
            return $data
        }
        throw "Unexpected write $path"
    }
    if ($Method -ne 'Get') { throw 'Unexpected method' }
    switch -Wildcard ($path) {
        "applications(appId='$client')*" {
            $type = if ($state.ExtraPermission) { 'Role' } else { 'Scope' }
            return @{ appId = $client; signInAudience = 'AzureADMyOrg'; publicClient = @{ redirectUris = @('http://127.0.0.1/') }; requiredResourceAccess = @(@{ resourceAppId = $fixtureApi; resourceAccess = @(@{ id = $basic; type = 'Scope' }, @{ id = $isolate; type = $type }) }) }
        }
        "servicePrincipals(appId='$client')*" { return @{ id = $sp; appId = $client; appOwnerOrganizationId = $tenant; accountEnabled = $true; appRoleAssignmentRequired = $state.RequireAssignment } }
        "servicePrincipals(appId='$fixtureApi')*" { return @{ id = $resource; appId = $fixtureApi; appOwnerOrganizationId = $tenant; accountEnabled = $true; oauth2PermissionScopes = @(@{ id = $basic; value = 'Mcp.Tools.Basic'; isEnabled = $true }, @{ id = $isolate; value = 'Mcp.Tools.Isolate'; isEnabled = $true }) } }
        "groups/$fixtureGroup/members*" { return @{ value = @(@{ id = $state.MemberId; '@odata.type' = '#microsoft.graph.user' }) } }
        "groups/$fixtureGroup*" { return @{ id = $fixtureGroup; displayName = 'Offline operators'; securityEnabled = $true; mailEnabled = $false } }
        "servicePrincipals/$sp/appRoleAssignedTo" { return @{ value = $state.Assignments } }
        'oauth2PermissionGrants?*' { return @{ value = $state.Grants } }
        default { throw "Unexpected fixture path $path" }
    }
}

function Assert-True($Condition, $Message) { if (-not $Condition) { throw $Message } }
function Get-TestPlan {
    $output = @(& $entry @params 6>&1)
    $sha = @($output | Where-Object { "$_" -match '^PlanSha256=[a-f0-9]{64}$' })
    Assert-True ($sha.Count -eq 1) 'Preview did not return a single digest'
    "$($sha[0])".Substring(11)
}
function Assert-Rejected($Pattern, [scriptblock]$Action) {
    $caught = $null
    try { $null = & $Action } catch { $caught = $_.Exception.Message }
    Assert-True ($caught -match $Pattern) "Expected rejection matching $Pattern; got $caught"
}

$digest = Get-TestPlan
Assert-True ($state.Writes.Count -eq 0) 'Read-only preview submitted a write'
$state.MemberId = '11111111-0000-0000-0000-000000000010'
Assert-Rejected 'state changed' { & $entry @params -Apply -ApprovedPlanSha256 $digest }
$state.MemberId = $user
$state.Assignments = @(@{ id = 'legacy'; principalType = 'User'; principalId = $user })
Assert-Rejected 'direct or unrelated assignments' { & $entry @params }
$state.Assignments = @()
$state.ExtraPermission = $true
Assert-Rejected 'Declare exactly' { & $entry @params }
$state.ExtraPermission = $false
$state.RequireAssignment = $false
Assert-Rejected 'already require assignment' { & $entry @params }
$state.RequireAssignment = $true
Assert-True ($state.Writes.Count -eq 0) 'Rejected changes submitted a write'

$verified = @(& $entry @params -Apply -ApprovedPlanSha256 $digest 6>&1)[-1]
Assert-True ($verified.GroupAssignmentVerified -and $verified.ConsentType -eq 'AllPrincipals' -and $verified.SignInTestRequired) 'Rollout readback missing'
Assert-True (($state.Writes -join ',') -eq "servicePrincipals/$sp/appRoleAssignedTo,oauth2PermissionGrants") 'Wrong write count or order'
$currentDigest = Get-TestPlan
$again = @(& $entry @params -Apply -ApprovedPlanSha256 $currentDigest 6>&1)[-1]
Assert-True ($state.Writes.Count -eq 2 -and $again.GroupAssignmentVerified) 'Desired state caused another write'
Write-Output 'Passed: preview, stale digest, direct assignment rejection, extra permission rejection, assignment gate, ordered apply, and no-op repeat.'
