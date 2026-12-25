#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][guid]$TenantId,
    [Parameter(Mandatory)][guid]$DesktopClientId,
    [Parameter(Mandatory)][guid]$ApiClientId,
    [Parameter(Mandatory)][guid]$GroupObjectId,
    [string]$ContextName = '21V',
    [switch]$Apply,
    [ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ApprovedPlanSha256
)

$ErrorActionPreference = 'Stop'
if ($DesktopClientId -eq $ApiClientId -or [guid]::Empty -in @($TenantId, $DesktopClientId, $ApiClientId, $GroupObjectId)) {
    throw 'Expected distinct desktop and resource application IDs, plus explicit tenant and group IDs.'
}
if ($Apply -and -not $ApprovedPlanSha256) { throw 'Review the read-only plan and supply its exact SHA-256 with -Apply.' }
$contexts = @(Get-AzContext -ListAvailable | Where-Object {
    $_.Name -ceq $ContextName -and $_.Environment.Name -ceq 'AzureChinaCloud' -and $_.Tenant.Id -eq "$TenantId"
})
if ($contexts.Count -ne 1) { throw 'Expected exactly one Azure China context for the supplied tenant.' }
$graphOrigin = 'https://microsoftgraph.chinacloudapi.cn/'
$token = (Get-AzAccessToken -ResourceUrl $graphOrigin -DefaultProfile $contexts[0]).Token
$scopes = @('Mcp.Tools.Basic', 'Mcp.Tools.Isolate')
$defaultAccess = [guid]::Empty.ToString()

function Invoke-Graph([string]$Method, [string]$Path, $Body) {
    $request = @{ Uri = $graphOrigin + 'v1.0/' + $Path; Method = $Method; Authentication = 'Bearer'; Token = $token; TimeoutSec = 25; MaximumRetryCount = 0; MaximumRedirection = 0 }
    if ($null -ne $Body) { $request.ContentType = 'application/json'; $request.Body = $Body | ConvertTo-Json -Depth 6 -Compress }
    try { Invoke-RestMethod @request }
    catch { throw "Graph $Method failed (HTTP $([int]$_.Exception.Response.StatusCode)). Read back current state before taking another action." }
}

function Get-Items([string]$Path) {
    $page = Invoke-Graph Get $Path
    if ($page.'@odata.nextLink') { throw 'This rollout entry point requires a fully reviewed pilot list (no continuation); use the portal for larger rollouts.' }
    $page.value | Where-Object { $_.id }
}

function Get-OperatorPlan {
    $app = Invoke-Graph Get ('applications(appId=''{0}'')?$select=appId,signInAudience,requiredResourceAccess,publicClient,web,spa,passwordCredentials,keyCredentials' -f $DesktopClientId)
    $desktop = Invoke-Graph Get ('servicePrincipals(appId=''{0}'')?$select=id,appId,accountEnabled,appRoleAssignmentRequired,appRoles,appOwnerOrganizationId' -f $DesktopClientId)
    $api = Invoke-Graph Get ('servicePrincipals(appId=''{0}'')?$select=id,appId,accountEnabled,oauth2PermissionScopes,appOwnerOrganizationId' -f $ApiClientId)
    $group = Invoke-Graph Get ('groups/{0}?$select=id,displayName,securityEnabled,mailEnabled' -f $GroupObjectId)
    if ($app.appId -ne "$DesktopClientId" -or $app.signInAudience -ne 'AzureADMyOrg' -or
        -not @($app.publicClient.redirectUris | Where-Object { $_ }).Count -or
        @($app.web.redirectUris | Where-Object { $_ }).Count -or @($app.spa.redirectUris | Where-Object { $_ }).Count -or
        @($app.passwordCredentials | Where-Object keyId).Count -or @($app.keyCredentials | Where-Object keyId).Count -or
        -not $desktop.id -or $desktop.appId -ne "$DesktopClientId" -or $desktop.appOwnerOrganizationId -ne "$TenantId" -or
        $desktop.accountEnabled -ne $true -or $desktop.appRoleAssignmentRequired -ne $true -or @($desktop.appRoles | Where-Object id).Count -or
        -not $api.id -or $api.appId -ne "$ApiClientId" -or $api.appOwnerOrganizationId -ne "$TenantId" -or $api.accountEnabled -ne $true -or
        $group.id -ne "$GroupObjectId" -or $group.securityEnabled -ne $true -or $group.mailEnabled -ne $false) {
        throw 'Expected a dedicated single-tenant public desktop app, an enabled same-tenant API, and a security-only group. The desktop enterprise app must already require assignment.'
    }
    $declared = @($app.requiredResourceAccess | Where-Object resourceAppId)
    $defined = @($api.oauth2PermissionScopes | Where-Object { $_.isEnabled -and $_.value -cin $scopes })
    if ($declared.Count -ne 1 -or $declared[0].resourceAppId -ne "$ApiClientId" -or $defined.Count -ne 2 -or
        @($declared[0].resourceAccess | Where-Object { $_.type -ne 'Scope' }).Count -or
        @(Compare-Object @($defined.id) @($declared[0].resourceAccess.id)).Count) {
        throw 'Declare exactly Basic and Isolate for this API in the desktop app registration first; no application permissions or other API declarations.'
    }

    $members = @(Get-Items ('groups/{0}/members?$select=id' -f $GroupObjectId))
    if (-not $members.Count -or @($members | Where-Object { $_.'@odata.type' -ne '#microsoft.graph.user' }).Count) {
        throw 'The reviewed operator group must contain at least one direct user and no nested groups or other principal types.'
    }
    $assignments = @(Get-Items "servicePrincipals/$($desktop.id)/appRoleAssignedTo")
    if ($assignments.Count -gt 1 -or @($assignments | Where-Object {
        $_.principalId -ne "$GroupObjectId" -or $_.principalType -ne 'Group' -or $_.resourceId -ne $desktop.id -or $_.appRoleId -ne $defaultAccess
    }).Count) { throw 'The desktop client has direct or unrelated assignments. Resolve them explicitly before broad delegated consent.' }
    $filter = [uri]::EscapeDataString("clientId eq '$($desktop.id)'")
    $grants = @(Get-Items ('oauth2PermissionGrants?$filter=' + $filter))
    if ($grants.Count -gt 1 -or @($grants | Where-Object {
        $_.clientId -ne $desktop.id -or $_.resourceId -ne $api.id -or $_.consentType -ne 'AllPrincipals' -or $null -ne $_.principalId -or
        @(Compare-Object $scopes @($_.scope -split '\s+') -CaseSensitive).Count
    }).Count) { throw 'Unexpected existing delegated grant. Review and remove old per-user grants separately; this script does not delete or expand any existing grant.' }

    [ordered]@{
        TenantId = "$TenantId"; DesktopClientId = "$DesktopClientId"; DesktopSpId = $desktop.id; ApiClientId = "$ApiClientId"; ApiSpId = $api.id
        GroupObjectId = "$GroupObjectId"; Group = $group.displayName; DirectUserIds = @($members.id | Sort-Object); Scope = $scopes -join ' '
        AssignmentRequired = $true; AddAssignment = ($assignments.Count -eq 0); AddConsent = ($grants.Count -eq 0)
    }
}

$plan = Get-OperatorPlan
$json = ConvertTo-Json -InputObject $plan -Depth 6 -Compress
$digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($json))).ToLowerInvariant()
[pscustomobject]$plan
Write-Information "PlanSha256=$digest" -InformationAction Continue
if (-not $Apply) { return }
if ($ApprovedPlanSha256 -ine $digest) { throw 'Directory state changed after review. Generate and approve a new plan.' }
if ($plan.AddAssignment) {
    $assignment = Invoke-Graph Post "servicePrincipals/$($plan.DesktopSpId)/appRoleAssignedTo" @{
        principalId = "$GroupObjectId"; resourceId = $plan.DesktopSpId; appRoleId = $defaultAccess
    }
    if (-not $assignment.id) { throw 'Assignment response not confirmed; no consent submitted.' }
}
$afterAssignment = Get-OperatorPlan
if ($afterAssignment.AddAssignment -or $afterAssignment.DesktopSpId -ne $plan.DesktopSpId -or
    $afterAssignment.ApiSpId -ne $plan.ApiSpId -or $afterAssignment.AddConsent -ne $plan.AddConsent -or
    @(Compare-Object $plan.DirectUserIds $afterAssignment.DirectUserIds).Count) { throw 'Assignment or consent state changed; no consent submitted.' }
if ($plan.AddConsent) {
    $grant = Invoke-Graph Post 'oauth2PermissionGrants' @{
        clientId = $plan.DesktopSpId; resourceId = $plan.ApiSpId; consentType = 'AllPrincipals'; scope = $plan.Scope
    }
    if (-not $grant.id) { throw 'Consent response not confirmed; read back before any retry.' }
}
$verified = Get-OperatorPlan
if ($verified.AddAssignment -or $verified.AddConsent -or $verified.DesktopSpId -ne $plan.DesktopSpId -or
    $verified.ApiSpId -ne $plan.ApiSpId -or @(Compare-Object $plan.DirectUserIds $verified.DirectUserIds).Count) {
    throw 'Final readback changed or is incomplete; do not report the rollout complete.'
}
[pscustomobject]@{ GroupAssignmentVerified = $true; ConsentType = 'AllPrincipals'; Scopes = $scopes; GroupMembers = $verified.DirectUserIds.Count; SignInTestRequired = $true }
