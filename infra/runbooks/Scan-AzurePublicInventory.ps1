#Requires -Version 7.6

<#
.SYNOPSIS
从 Azure China Resource Graph 和 DNS 发现公网资产，并将库存快照发布到 PostgreSQL。

.DESCRIPTION
此 Runbook 使用 Azure Automation 系统分配的托管标识只读扫描指定管理组及其后代订阅中的
Azure 公开 IP、公开端口、服务端点和 Azure DNS 记录。

扫描只保留证据和资源映射，不修改 Azure 资源。数据库发布使用单个 PostgreSQL
事务；任一收集或发布步骤失败时不会替换最后成功的库存代次。

.PARAMETER ManagementGroupIds
逗号、空格或分号分隔的管理组 ID。每个值必须是有效的非空管理组名称。

.PARAMETER PostgresHost
PostgreSQL Flexible Server 的完全限定域名。发布数据库时必需。

.PARAMETER PostgresDatabase
保存库存代次和映射的 PostgreSQL 数据库名称。

.PARAMETER IdentityName
Azure Automation 托管标识对应的 PostgreSQL Entra 主体名称。

.PARAMETER ArmEndpoint
Azure Resource Manager 和 Azure CLI 所使用的云端点。

.PARAMETER PostgresTokenResource
申请 PostgreSQL Entra 访问令牌时使用的 OAuth 资源/Audience。
这是令牌受众，不是数据库主机名。

.PARAMETER DnsOverHttpsUrl
用于解析主机名的 DNS over HTTPS 端点。

.PARAMETER DnsParallelism
同时解析主机名的最大并行度，范围为 1 到 32。

.PARAMETER MaxHostNames
单次扫描允许解析的最大主机名数量，范围为 1 到 50000。

.PARAMETER SkipDatabasePublish
只收集并输出库存，不发布到 PostgreSQL。用于诊断和本地验证。

.PARAMETER SelfTest
运行不依赖 Azure 或数据库的内置单元检查，然后退出。

.EXAMPLE
.\Scan-AzurePublicInventory.ps1 -ManagementGroupIds '<management-group-id>' `
    -PostgresHost '<server>.postgres.database.chinacloudapi.cn' `
    -IdentityName '<managed-identity-name>'

扫描一个管理组及其后代订阅并发布到 PostgreSQL。

.EXAMPLE
.\Scan-AzurePublicInventory.ps1 -ManagementGroupIds '<management-group-id>' -SkipDatabasePublish

只收集库存并输出摘要，不需要数据库连接。

.NOTES
Runbook 需要 Azure Automation 的 IDENTITY_ENDPOINT 和 IDENTITY_HEADER 环境变量。
托管标识至少需要在每个指定管理组上具有向后代订阅继承的 Reader 权限。
运行时会从 NuGet 下载并验证 Npgsql 包，因此 Automation 沙箱必须允许访问 NuGet.org。
#>

[CmdletBinding()]
param(
    [string] $ManagementGroupIds,
    [string] $PostgresHost,
    [string] $PostgresDatabase = 'inventory',
    [string] $IdentityName,
    [string] $ArmEndpoint = 'https://management.chinacloudapi.cn/',
    [string] $PostgresTokenResource = 'https://ossrdbms-aad.database.chinacloudapi.cn',
    [string] $DnsOverHttpsUrl = 'https://dns.alidns.com/resolve',
    [ValidateRange(1, 32)]
    [int] $DnsParallelism = 12,
    [ValidateRange(1, 50000)]
    [int] $MaxHostNames = 50000,
    [switch] $SkipDatabasePublish,
    [switch] $SelfTest
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$script:NpgsqlPackageHash = '324E5940F640B6EE2CA07C941F0A439558181A0EFC109BB01B46B82A854FDAA4BA53729B6BB474115209E3ED0EF231E8317A4EA998088EEAFC6CB8B3D62B9C75'
$script:NpgsqlPackageUrl = 'https://api.nuget.org/v3-flatcontainer/npgsql/10.0.0/npgsql.10.0.0.nupkg'
$script:ArmToken = $null
$script:ArmTokenExpiresAt = [DateTimeOffset]::MinValue

function ConvertTo-ManagementGroupIdList {
    param([string] $Value)

    $ids = @($Value -split '[,\s;]+' | Where-Object { $_ } | ForEach-Object { $_.Trim() } | Select-Object -Unique)
    if ($ids.Count -eq 0) {
        throw 'At least one management group ID is required.'
    }
    foreach ($id in $ids) {
        if ($id.Length -gt 90 -or $id -notmatch '^[a-zA-Z0-9._()\-]+$') {
            throw "Invalid management group ID '$id'."
        }
    }
    $ids
}

function Get-ObjectValue {
    param(
        [object] $InputObject,
        [string[]] $Path
    )

    $value = $InputObject
    foreach ($segment in $Path) {
        if ($null -eq $value) {
            return $null
        }
        if ($value -is [System.Collections.IDictionary]) {
            $value = if ($value.Contains($segment)) { $value[$segment] } else { $null }
            continue
        }
        $property = $value.PSObject.Properties[$segment]
        $value = if ($property) { $property.Value } else { $null }
    }
    $value
}

function Expand-StringValue {
    param(
        [object] $Value,
        [string] $Path = '$',
        [int] $Depth = 0
    )

    if ($null -eq $Value -or $Depth -gt 12) {
        return
    }
    if ($Value -is [string]) {
        if ($Value.Trim()) {
            [PSCustomObject]@{ Path = $Path; Value = $Value.Trim() }
        }
        return
    }
    if ($Value -is [System.Collections.IDictionary]) {
        foreach ($entry in $Value.GetEnumerator()) {
            Expand-StringValue -Value $entry.Value -Path "$Path.$($entry.Key)" -Depth ($Depth + 1)
        }
        return
    }
    if ($Value -is [array] -or
        ($Value -is [System.Collections.IEnumerable] -and $Value -isnot [System.Collections.IDictionary])) {
        $index = 0
        foreach ($item in $Value) {
            Expand-StringValue -Value $item -Path "$Path[$index]" -Depth ($Depth + 1)
            $index++
        }
        return
    }
    if ($Value -is [bool] -or $Value -is [ValueType]) {
        return
    }
    foreach ($property in $Value.PSObject.Properties) {
        Expand-StringValue -Value $property.Value -Path "$Path.$($property.Name)" -Depth ($Depth + 1)
    }
}

function Test-IpAddress {
    param([string] $Value)

    $address = $null
    [System.Net.IPAddress]::TryParse($Value.Trim(), [ref] $address)
}

function Test-PrivateIpAddress {
    param([string] $Value)

    $address = $null
    if (-not [System.Net.IPAddress]::TryParse($Value.Trim(), [ref] $address)) {
        return $false
    }
    if ([System.Net.IPAddress]::IsLoopback($address)) {
        return $true
    }
    if ($address.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetworkV6) {
        return $address.IsIPv6LinkLocal -or $address.IsIPv6SiteLocal -or (($address.GetAddressBytes()[0] -band 0xFE) -eq 0xFC)
    }
    $bytes = $address.GetAddressBytes()
    ($bytes[0] -eq 10) -or
        ($bytes[0] -eq 127) -or
        ($bytes[0] -eq 100 -and $bytes[1] -ge 64 -and $bytes[1] -le 127) -or
        ($bytes[0] -eq 169 -and $bytes[1] -eq 254) -or
        ($bytes[0] -eq 172 -and $bytes[1] -ge 16 -and $bytes[1] -le 31) -or
        ($bytes[0] -eq 192 -and $bytes[1] -eq 168)
}

function ConvertTo-HostName {
    param([string] $Value)

    $text = $Value.Trim()
    if (-not $text) {
        return
    }
    $hostName = if ($text -match '^[a-z][a-z0-9+.-]*://') {
        try {
            ([uri] $text).Host
        }
        catch {
            ''
        }
    }
    else {
        ($text -split '[/:]')[0]
    }
    $hostName = $hostName.TrimEnd('.').ToLowerInvariant()
    if ($hostName.StartsWith('*') -or $hostName -notmatch '^[a-z0-9.-]+$' -or
        -not $hostName.Contains('.') -or (Test-IpAddress $hostName)) {
        return
    }
    $hostName
}

function Add-InventoryMapping {
    param(
        [System.Collections.Generic.Dictionary[string, object]] $Index,
        [string] $SubscriptionId,
        [string] $ResourceId,
        [string] $ResourceType,
        [string] $ResourceName,
        [AllowNull()]
        [string] $IpAddress,
        [AllowNull()]
        [string] $HostName,
        [string] $IngressPath,
        [string] $EvidenceSource,
        [DateTimeOffset] $ObservedAt
    )

    if ($IpAddress) {
        $addressPart = ($IpAddress -split '/')[0]
        if (-not (Test-IpAddress $addressPart)) {
            throw "Invalid mapping address '$IpAddress'."
        }
        $IpAddress = $IpAddress.ToLowerInvariant()
    }
    if ($HostName) {
        $HostName = (ConvertTo-HostName $HostName)
        if (-not $HostName) {
            throw 'Invalid mapping host name.'
        }
    }
    if (-not $IpAddress -and -not $HostName) {
        return
    }
    $key = @(
        $IpAddress,
        $HostName,
        $ResourceId,
        $IngressPath,
        $EvidenceSource
    ).ForEach({ "$_".ToLowerInvariant() }) -join '|'
    if ($Index.ContainsKey($key)) {
        return
    }
    $Index[$key] = [PSCustomObject][ordered]@{
        mapping_id = [guid]::NewGuid()
        subscription_id = $SubscriptionId
        resource_id = $ResourceId
        resource_type = $ResourceType
        resource_name = $ResourceName
        ip_address = $IpAddress
        hostname = $HostName
        ingress_path = $IngressPath
        evidence_source = $EvidenceSource
        observed_at = $ObservedAt.ToString('o')
    }
}

function Add-VirtualMachineOwnerMappings {
    param(
        [System.Collections.Generic.Dictionary[string, object]] $Index,
        [System.Collections.Generic.Dictionary[string, object]] $VmOwnerIndex,
        [object] $NicOwner,
        [string] $IpAddress,
        [AllowNull()]
        [string] $HostName,
        [DateTimeOffset] $ObservedAt
    )

    if ($NicOwner.ResourceType -ine 'microsoft.network/networkinterfaces') {
        return
    }

    $nicId = ([string] $NicOwner.ResourceId).ToLowerInvariant()
    if (-not $VmOwnerIndex.ContainsKey($nicId)) {
        return
    }

    foreach ($vmOwner in $VmOwnerIndex[$nicId]) {
        Add-InventoryMapping -Index $Index `
            -SubscriptionId $vmOwner.subscriptionId `
            -ResourceId $vmOwner.vmId `
            -ResourceType 'microsoft.compute/virtualmachines' `
            -ResourceName $vmOwner.vmName `
            -IpAddress $IpAddress -HostName $HostName `
            -IngressPath "$($NicOwner.IngressPath) -> properties.networkProfile.networkInterfaces" `
            -EvidenceSource 'arg-public-ip-vm-owner' -ObservedAt $ObservedAt
    }
}

function Get-ManagedIdentityToken {
    param([string] $Resource)

    # 缓存令牌时同时检查资源受众，避免 ARM 令牌误用于 PostgreSQL。
    if ($script:ArmToken -and $Resource -ieq $script:ArmToken.Resource -and
        $script:ArmTokenExpiresAt -gt [DateTimeOffset]::UtcNow.AddMinutes(5)) {
        return $script:ArmToken.Token
    }
    if (-not $env:IDENTITY_ENDPOINT -or -not $env:IDENTITY_HEADER) {
        throw 'Azure Automation managed identity endpoint or header is unavailable.'
    }
    $escapedResource = [uri]::EscapeDataString($Resource)
    $response = Invoke-RestMethod -Method Get `
        -Uri "$($env:IDENTITY_ENDPOINT)?resource=$escapedResource&api-version=2019-08-01" `
        -Headers @{ 'X-IDENTITY-HEADER' = $env:IDENTITY_HEADER }
    if (-not $response.access_token) {
        throw "Managed identity returned no token for $Resource."
    }
    $script:ArmToken = [PSCustomObject]@{
        Resource = $Resource
        Token = [string] $response.access_token
    }
    $expiresOn = [DateTimeOffset]::UtcNow.AddMinutes(30)
    $expiry = 0L
    if ([long]::TryParse([string] $response.expires_on, [ref] $expiry)) {
        $expiresOn = [DateTimeOffset]::FromUnixTimeSeconds($expiry)
    }
    $script:ArmTokenExpiresAt = $expiresOn
    $script:ArmToken.Token
}

function Invoke-ArmRequest {
    param(
        [Parameter(Mandatory)]
        [string] $ArmEndpoint,
        [Parameter(Mandatory)]
        [string] $Uri,
        [string] $Method = 'GET',
        [object] $Body
    )

    $url = if ($Uri -match '^https?://') { $Uri } else { $ArmEndpoint.TrimEnd('/') + '/' + $Uri.TrimStart('/') }
    $jsonBody = if ($null -ne $Body) { $Body | ConvertTo-Json -Depth 40 -Compress } else { $null }
    for ($attempt = 1; $attempt -le 6; $attempt++) {
        $statusCode = 0
        $responseHeaders = $null
        $request = @{
            Method = $Method
            Uri = $url
            Headers = @{ Authorization = "Bearer $(Get-ManagedIdentityToken -Resource $ArmEndpoint)" }
            MaximumRedirection = 0
            SkipHttpErrorCheck = $true
            StatusCodeVariable = 'statusCode'
            ResponseHeadersVariable = 'responseHeaders'
        }
        if ($jsonBody) {
            $request.Body = [System.Text.Encoding]::UTF8.GetBytes($jsonBody)
            $request.ContentType = 'application/json; charset=utf-8'
        }
        try {
            $response = Invoke-RestMethod @request
        }
        catch {
            if ($attempt -lt 6) {
                Start-Sleep -Seconds ([math]::Min(30, [math]::Pow(2, $attempt)))
                continue
            }
            throw "$Method $Uri failed: $($_.Exception.Message)"
        }
        if ($statusCode -ge 200 -and $statusCode -lt 300) {
            return $response
        }
        if ($statusCode -eq 401 -and $attempt -eq 1) {
            $script:ArmToken = $null
            $script:ArmTokenExpiresAt = [DateTimeOffset]::MinValue
            continue
        }
        if (($statusCode -eq 429 -or $statusCode -ge 500) -and $attempt -lt 6) {
            $delay = [math]::Min(60, [math]::Pow(2, $attempt))
            $retryAfter = if ($responseHeaders -and $responseHeaders.ContainsKey('Retry-After')) {
                "$(@($responseHeaders['Retry-After'])[0])"
            }
            else {
                ''
            }
            $parsedDelay = 0
            if ([int]::TryParse($retryAfter, [ref] $parsedDelay) -and $parsedDelay -gt 0) {
                $delay = [math]::Min(120, $parsedDelay)
            }
            Start-Sleep -Seconds $delay
            continue
        }
        $message = [string] (Get-ObjectValue $response @('error', 'message'))
        if (-not $message) {
            $message = ($response | Out-String).Trim()
        }
        throw "HTTP $statusCode for $Method ${Uri}: $message"
    }
    throw "HTTP retries exhausted for $Method $Uri."
}

function Get-ArmList {
    param(
        [string] $ArmEndpoint,
        [string] $Uri
    )

    $expectedUri = [uri]::new([uri] $ArmEndpoint, $Uri)
    $visited = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
    $next = $expectedUri.AbsoluteUri
    while ($next) {
        $pageUri = [uri]::new($expectedUri, $next)
        if ($pageUri.GetLeftPart([UriPartial]::Authority) -ine $expectedUri.GetLeftPart([UriPartial]::Authority) -or
            $pageUri.UserInfo -or $pageUri.Fragment -or $pageUri.AbsolutePath -ine $expectedUri.AbsolutePath -or
            -not $visited.Add($pageUri.AbsoluteUri)) {
            throw 'Invalid or repeated ARM list continuation.'
        }
        $page = Invoke-ArmRequest -ArmEndpoint $ArmEndpoint -Uri $pageUri.AbsoluteUri
        Get-InventoryResponseArray $page 'value' | ForEach-Object { $_ }
        $next = [string] (Get-ObjectValue $page @('nextLink'))
    }
}

function Get-InventoryResponseArray {
    param([object] $Response, [string] $Name)

    $items = if ($Response -is [System.Collections.IDictionary]) {
        ,$Response[$Name]
    }
    elseif ($null -ne $Response -and $Response.PSObject.Properties[$Name]) {
        ,$Response.PSObject.Properties[$Name].Value
    }
    if ($items -isnot [array]) {
        throw "Expected an array named '$Name' in the inventory API response."
    }
    return ,$items
}

function Get-ManagementGroupSubscriptionIds {
    param([string] $ArmEndpoint, [string[]] $ManagementGroupIdList)

    $baseUri = [uri] $ArmEndpoint
    $ids = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($managementGroupId in $ManagementGroupIdList) {
        $path = "/providers/Microsoft.Management/managementGroups/$managementGroupId/descendants"
        $expectedUri = [uri]::new($baseUri, "${path}?api-version=2020-05-01")
        $next = $expectedUri.AbsoluteUri
        $visited = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
        while ($next) {
            $uri = [uri]::new($expectedUri, $next)
            if ($uri.GetLeftPart([UriPartial]::Authority) -ine $expectedUri.GetLeftPart([UriPartial]::Authority) -or
                $uri.UserInfo -or $uri.Fragment -or $uri.AbsolutePath -ine $expectedUri.AbsolutePath -or
                -not $visited.Add($uri.AbsoluteUri)) {
                throw 'Invalid or repeated management group descendants continuation.'
            }
            $page = Invoke-ArmRequest -ArmEndpoint $ArmEndpoint -Uri $uri.AbsoluteUri
            foreach ($member in (Get-InventoryResponseArray $page 'value')) {
                $id = [string] (Get-ObjectValue $member @('id'))
                if ($id -match '^/providers/Microsoft\.Management/managementGroups/[^/]+$') {
                    continue
                }
                if ($id -notmatch '^/subscriptions/([^/]+)$') {
                    throw 'Unexpected management group descendant resource ID.'
                }
                $subscription = [guid]::Empty
                if (-not [guid]::TryParseExact($Matches[1], 'D', [ref] $subscription) -or $subscription -eq [guid]::Empty) {
                    throw 'Invalid management group descendant subscription ID.'
                }
                [void] $ids.Add($subscription.ToString('D'))
                if ($ids.Count -gt 10000) {
                    throw 'Management group inventory scope exceeds 10000 subscriptions; split it into approved non-root scopes before scanning.'
                }
            }
            $next = [string] (Get-ObjectValue $page @('nextLink'))
        }
    }
    $ids | Sort-Object
}

function Invoke-ResourceGraph {
    param(
        [string] $ArmEndpoint,
        [string[]] $ManagementGroupIdList,
        [string] $Query
    )

    $skipToken = $null
    $visited = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
    $rows = [System.Collections.Generic.List[object]]::new()
    do {
        $options = [ordered]@{
            '$top' = 1000
            resultFormat = 'objectArray'
            allowPartialScopes = $false
        }
        if ($skipToken) {
            $options['$skipToken'] = $skipToken
        }
        $page = Invoke-ArmRequest -ArmEndpoint $ArmEndpoint -Method POST `
            -Uri '/providers/Microsoft.ResourceGraph/resources?api-version=2022-10-01' `
            -Body ([ordered]@{
                    managementGroups = @($ManagementGroupIdList)
                    query = $Query
                    options = $options
                })
        $pageRows = Get-InventoryResponseArray $page 'data'
        $resultTruncated = $false
        $totalRecords = 0L
        $pageCount = 0L
        if (-not [bool]::TryParse([string] (Get-ObjectValue $page @('resultTruncated')), [ref] $resultTruncated) -or
            -not [long]::TryParse([string] (Get-ObjectValue $page @('totalRecords')), [ref] $totalRecords) -or
            -not [long]::TryParse([string] (Get-ObjectValue $page @('count')), [ref] $pageCount) -or
            $pageCount -ne $pageRows.Count -or $totalRecords -lt $pageCount) {
            throw 'Resource Graph returned invalid inventory pagination metadata.'
        }
        foreach ($row in $pageRows) {
            if ($null -eq $row) {
                throw 'Resource Graph returned a null inventory row.'
            }
            $rows.Add($row)
        }
        $skipToken = [string] (Get-ObjectValue $page @('$skipToken'))
        if ($skipToken -and -not $visited.Add($skipToken)) {
            throw 'Resource Graph returned a repeated continuation token.'
        }
        if (-not $skipToken -and ($resultTruncated -or $totalRecords -ne $rows.Count)) {
            throw 'Resource Graph reported a truncated result without a continuation token or an inconsistent total.'
        }
    } while ($skipToken)
    $rows.ToArray()
}

$script:SubscriptionCoverageQuery = @'
ResourceContainers
| where type =~ 'microsoft.resources/subscriptions'
| project id, subscriptionId
| order by id asc
'@

$script:Queries = [ordered]@{
    PublicIps = @'
Resources
| where type in~ ('microsoft.network/publicipaddresses', 'microsoft.network/publicipprefixes')
| project id, name, type, kind, location, resourceGroup, subscriptionId,
    ipAddress = tostring(properties.ipAddress),
    prefix = tostring(properties.ipPrefix),
    allocatedAddresses = properties.publicIPAddresses,
    fqdn = tostring(properties.dnsSettings.fqdn),
    attachmentId = tostring(properties.ipConfiguration.id)
| order by id asc
'@
    Owners = @'
Resources
| where type !~ 'microsoft.network/publicipaddresses'
| where tostring(properties) contains '/publicIPAddresses/'
| project id, name, type, location, resourceGroup, subscriptionId, properties
| order by id asc
'@
    VmInterfaces = @'
Resources
| where type =~ 'microsoft.compute/virtualmachines'
| mv-expand networkInterface = properties.networkProfile.networkInterfaces
| where isnotempty(networkInterface.id)
| project nicId = tolower(tostring(networkInterface.id)), vmId = id,
    vmName = name, subscriptionId
| order by nicId asc, vmId asc
'@
    Endpoints = @'
Resources
| where type in~ (
    'microsoft.web/sites', 'microsoft.web/sites/slots', 'microsoft.web/hostingenvironments',
    'microsoft.apimanagement/service', 'microsoft.containerservice/managedclusters',
    'microsoft.storage/storageaccounts', 'microsoft.keyvault/vaults',
    'microsoft.cognitiveservices/accounts', 'microsoft.documentdb/databaseaccounts',
    'microsoft.search/searchservices', 'microsoft.sql/servers',
    'microsoft.sql/managedinstances', 'microsoft.cache/redis',
    'microsoft.eventhub/namespaces', 'microsoft.servicebus/namespaces',
    'microsoft.machinelearningservices/workspaces', 'microsoft.containerregistry/registries',
    'microsoft.dbformysql/flexibleservers', 'microsoft.dbforpostgresql/flexibleservers',
    'microsoft.dbformysql/servers', 'microsoft.dbforpostgresql/servers',
    'microsoft.dbformariadb/servers', 'microsoft.containerinstance/containergroups',
    'microsoft.app/managedenvironments', 'microsoft.app/containerapps',
    'microsoft.logic/workflows', 'microsoft.synapse/workspaces',
    'microsoft.databricks/workspaces', 'microsoft.servicefabric/clusters',
    'microsoft.servicefabric/managedclusters', 'microsoft.batch/batchaccounts',
    'microsoft.appplatform/spring', 'microsoft.network/trafficmanagerprofiles',
    'microsoft.cdn/profiles/endpoints', 'microsoft.cdn/profiles/afdendpoints',
    'microsoft.operationalinsights/workspaces', 'microsoft.insights/components',
    'microsoft.insights/datacollectionendpoints', 'microsoft.notificationhubs/namespaces',
    'microsoft.relay/namespaces', 'microsoft.signalrservice/signalr',
    'microsoft.signalrservice/webpubsub', 'microsoft.devices/iothubs',
    'microsoft.eventgrid/topics', 'microsoft.eventgrid/domains',
    'microsoft.eventgrid/namespaces', 'microsoft.kusto/clusters',
    'microsoft.appconfiguration/configurationstores', 'microsoft.dashboard/grafana',
    'microsoft.purview/accounts', 'microsoft.keyvault/managedhsms',
    'microsoft.network/applicationgateways', 'microsoft.network/azurefirewalls'
)
| project id, name, type, location, resourceGroup, subscriptionId,
    publicNetworkAccess = tostring(coalesce(properties.publicNetworkAccess,
        properties.network.publicNetworkAccess)),
    endpointValues = pack(
        'defaultHostName', properties.defaultHostName,
        'hostNames', properties.hostNames,
        'enabledHostNames', properties.enabledHostNames,
        'gatewayUrl', properties.gatewayUrl,
        'gatewayRegionalUrl', properties.gatewayRegionalUrl,
        'fullyQualifiedDomainName', properties.fullyQualifiedDomainName,
        'fqdn', coalesce(properties.fqdn, properties.dnsConfig.fqdn),
        'hostName', properties.hostName,
        'endpoint', properties.endpoint,
        'vaultUri', properties.vaultUri,
        'documentEndpoint', properties.documentEndpoint,
        'loginServer', properties.loginServer,
        'serviceBusEndpoint', properties.serviceBusEndpoint,
        'workspaceUrl', properties.workspaceUrl,
        'accountEndpoint', properties.accountEndpoint,
        'primaryEndpoints', properties.primaryEndpoints,
        'secondaryEndpoints', properties.secondaryEndpoints,
        'portalUrls', pack_array(properties.developerPortalUrl, properties.portalUrl,
            properties.managementApiUrl, properties.scmUrl),
        'endpoints', properties.endpoints,
        'connectivityEndpoints', properties.connectivityEndpoints,
        'hostnameConfigurations', properties.hostnameConfigurations,
        'customDomains', properties.customDomains),
    platformIpValues = pack(
        'inboundIpAddress', properties.inboundIpAddress,
        'possibleInboundIpAddresses', properties.possibleInboundIpAddresses,
        'publicIPAddresses', properties.publicIPAddresses,
        'additionalLocations', properties.additionalLocations,
        'staticIp', properties.staticIp,
        'ipAddress', properties.ipAddress,
        'hubPublicIps', properties.hubIPAddresses.publicIPs.addresses,
        'serviceIpAddresses', properties.externalInboundIpAddresses)
| order by id asc
'@
    DnsZones = @'
Resources
| where type =~ 'microsoft.network/dnszones'
| project id, name, type, resourceGroup, subscriptionId
| order by id asc
'@
}

function Find-PublicIpReference {
    param(
        [object] $Value,
        [string] $Path = '$'
    )

    if ($Value -is [string]) {
        if ($Value -match '(?i)^(/subscriptions/[^/]+/resourceGroups/[^/]+/providers/Microsoft\.Network/publicIPAddresses/[^/]+)$') {
            [PSCustomObject]@{ PublicIpId = $Matches[1]; Path = $Path }
        }
        return
    }
    if ($null -eq $Value) {
        return
    }
    if ($Value -is [System.Collections.IDictionary]) {
        foreach ($entry in $Value.GetEnumerator()) {
            Find-PublicIpReference -Value $entry.Value -Path "$Path.$($entry.Key)"
        }
        return
    }
    if ($Value -is [System.Collections.IEnumerable] -and $Value -isnot [string]) {
        $index = 0
        foreach ($item in $Value) {
            Find-PublicIpReference -Value $item -Path "$Path[$index]"
            $index++
        }
        return
    }
    foreach ($property in $Value.PSObject.Properties) {
        Find-PublicIpReference -Value $property.Value -Path "$Path.$($property.Name)"
    }
}

function Add-ApplicationGatewayListenerMappings {
    param(
        [System.Collections.Generic.Dictionary[string, object]] $Index,
        [System.Collections.Generic.Dictionary[string, string]] $PublicIpIndex,
        [object] $Gateway,
        [DateTimeOffset] $ObservedAt
    )

    $frontendIps = [System.Collections.Generic.Dictionary[string, string]]::new(
        [System.StringComparer]::OrdinalIgnoreCase)
    foreach ($frontend in @(Get-ObjectValue $Gateway @('properties', 'frontendIPConfigurations'))) {
        $frontendId = [string] (Get-ObjectValue $frontend @('id'))
        $publicIpId = [string] (Get-ObjectValue $frontend @('properties', 'publicIPAddress', 'id'))
        if ($frontendId -and $PublicIpIndex.ContainsKey($publicIpId)) {
            $frontendIps[$frontendId] = $PublicIpIndex[$publicIpId]
        }
    }

    $listeners = @(Get-ObjectValue $Gateway @('properties', 'httpListeners'))
    for ($i = 0; $i -lt $listeners.Count; $i++) {
        $listener = $listeners[$i]
        $frontendId = [string] (Get-ObjectValue $listener @('properties', 'frontendIPConfiguration', 'id'))
        if (-not $frontendIps.ContainsKey($frontendId)) {
            continue
        }

        $names = @(Get-ObjectValue $listener @('properties', 'hostName')) +
            @(Get-ObjectValue $listener @('properties', 'hostNames'))
        foreach ($name in $names) {
            # Only literal DNS names are evidence; do not extract hosts from URLs or expand wildcards.
            if ($name -isnot [string] -or $name.Length -gt 254 -or
                $name -notmatch '^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+\.?\z' -or
                (Test-IpAddress $name.TrimEnd('.')) -or $name.TrimEnd('.').Length -gt 253) {
                continue
            }
            # This is listener configuration evidence, not reachability or isolation authorization.
            Add-InventoryMapping -Index $Index `
                -SubscriptionId ([string] $Gateway.subscriptionId) `
                -ResourceId ([string] $Gateway.id) `
                -ResourceType ([string] $Gateway.type) `
                -ResourceName ([string] $Gateway.name) `
                -IpAddress $frontendIps[$frontendId] -HostName $name `
                -IngressPath "$.httpListeners[$i].properties" `
                -EvidenceSource 'arg-application-gateway-listener-hostname' -ObservedAt $ObservedAt
        }
    }
}

function Add-Candidate {
    param(
        [System.Collections.Generic.Dictionary[string, object]] $Candidates,
        [string] $HostName,
        [object] $Candidate
    )

    $key = $HostName.ToLowerInvariant()
    if (-not $Candidates.ContainsKey($key)) {
        $Candidates[$key] = [System.Collections.Generic.List[object]]::new()
    }
    $existing = $Candidates[$key]
    if (-not @($existing | Where-Object {
                $_.ResourceId -ieq $Candidate.ResourceId -and $_.IngressPath -ieq $Candidate.IngressPath
            })) {
        $existing.Add($Candidate)
    }
}

function Get-EndpointEvidenceSource {
    param(
        [object] $Endpoint,
        [string] $EvidenceKind
    )

    $prefix = 'arg'
    if ([string] $Endpoint.type -ieq 'microsoft.web/sites') {
        $kind = [string] (Get-ObjectValue $Endpoint @('kind'))
        $prefix = if ($kind -match '(?i)\bfunctionapp\b') {
            'arg-function-app'
        }
        else {
            'arg-web-app'
        }
    }
    "$prefix-$EvidenceKind"
}

function Resolve-InventoryHostName {
    param(
        [string[]] $HostNames,
        [string] $DnsOverHttpsUrl,
        [int] $Parallelism
    )

    @($HostNames | Select-Object -Unique | ForEach-Object -ThrottleLimit $Parallelism -Parallel {
            $hostName = $_.ToLowerInvariant().TrimEnd('.')
            $addresses = [System.Collections.Generic.List[string]]::new()
            $cnames = [System.Collections.Generic.List[string]]::new()
            $resolver = 'dns-over-https'
            $errorText = $null
            try {
                foreach ($type in @(1, 28)) {
                    $response = $null
                    for ($attempt = 1; $attempt -le 3 -and $null -eq $response; $attempt++) {
                        try {
                            $response = Invoke-RestMethod -Method Get `
                                -Uri ("{0}?name={1}&type={2}" -f $using:DnsOverHttpsUrl,
                                    [uri]::EscapeDataString($hostName), $type) `
                                -Headers @{ accept = 'application/dns-json' } -TimeoutSec 15
                        }
                        catch {
                            if ($attempt -eq 3) {
                                throw
                            }
                            Start-Sleep -Milliseconds (500 * $attempt)
                        }
                    }
                    if ([int] $response.Status -eq 3) {
                        continue
                    }
                    if ([int] $response.Status -ne 0) {
                        throw "DNS response status $($response.Status)."
                    }
                    foreach ($answer in @(Get-Variable response -ValueOnly).Answer) {
                        if ([int] $answer.type -in @(1, 28)) {
                            $addresses.Add(([string] $answer.data).Trim())
                        }
                        elseif ([int] $answer.type -eq 5) {
                            $cnames.Add(([string] $answer.data).TrimEnd('.').ToLowerInvariant())
                        }
                    }
                }
            }
            catch {
                $errorText = $_.Exception.Message
            }
            if ($addresses.Count -eq 0 -and $errorText) {
                try {
                    foreach ($address in [System.Net.Dns]::GetHostAddresses($hostName)) {
                        $addresses.Add($address.IPAddressToString)
                    }
                    $resolver = 'system-dns'
                    $errorText = $null
                }
                catch {
                    $fallback = $_.Exception
                    while ($fallback.InnerException) {
                        $fallback = $fallback.InnerException
                    }
                    $errorText = "$errorText; system DNS: $($fallback.Message)"
                }
            }
            [PSCustomObject]@{
                HostName = $hostName
                Addresses = @($addresses | Select-Object -Unique)
                Cnames = @($cnames | Select-Object -Unique)
                Resolver = $resolver
                Error = $errorText
            }
        })
}

function Add-NpgsqlAssembly {
    $directory = Join-Path ([System.IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
    [void] [System.IO.Directory]::CreateDirectory($directory)
    $packagePath = Join-Path $directory 'npgsql.nupkg'
    $assemblyPath = Join-Path $directory 'Npgsql.dll'
    try {
        Invoke-WebRequest -Uri $script:NpgsqlPackageUrl -OutFile $packagePath
        if ((Get-FileHash -LiteralPath $packagePath -Algorithm SHA512).Hash -ne $script:NpgsqlPackageHash) {
            throw 'Npgsql package integrity verification failed.'
        }
        $archive = [System.IO.Compression.ZipFile]::OpenRead($packagePath)
        try {
            $entry = $archive.GetEntry('lib/net10.0/Npgsql.dll')
            if ($null -eq $entry) {
                throw 'The verified Npgsql package does not contain the expected .NET 10 assembly.'
            }
            [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $assemblyPath)
        }
        finally {
            $archive.Dispose()
        }
        Add-Type -Path $assemblyPath
    }
    finally {
        if (Test-Path -LiteralPath $packagePath) {
            Remove-Item -LiteralPath $packagePath -Force
        }
    }
}

function Publish-InventoryGeneration {
    param(
        [string] $PostgresHost,
        [string] $PostgresDatabase,
        [string] $PostgresTokenResource,
        [string] $IdentityName,
        [guid] $GenerationId,
        [DateTimeOffset] $StartedAt,
        [object[]] $Mappings,
        [object[]] $Logs
    )

    Add-NpgsqlAssembly
    $token = Invoke-RestMethod -Method Get `
        -Uri ("$($env:IDENTITY_ENDPOINT)?resource={0}&api-version=2019-08-01" -f [uri]::EscapeDataString($PostgresTokenResource)) `
        -Headers @{ 'X-IDENTITY-HEADER' = $env:IDENTITY_HEADER }
    if (-not $token.access_token) {
        throw 'Managed identity returned no PostgreSQL access token.'
    }
    $builder = [Npgsql.NpgsqlConnectionStringBuilder]::new()
    $builder.Host = $PostgresHost
    $builder.Database = $PostgresDatabase
    $builder.Username = $IdentityName
    $builder.Password = $token.access_token
    $builder.SslMode = [Npgsql.SslMode]::VerifyFull
    $builder.Pooling = $false
    $builder.Timeout = 30

    $connection = [Npgsql.NpgsqlConnection]::new($builder.ConnectionString)
    try {
        $connection.Open()
        $probe = $connection.CreateCommand()
        try {
            $probe.CommandText = 'SELECT 1'
            if ($probe.ExecuteScalar() -ne 1) {
                throw 'PostgreSQL SELECT 1 validation failed.'
            }
        }
        finally {
            $probe.Dispose()
        }

        $transaction = $connection.BeginTransaction()
        $committed = $false
        try {
            $command = $connection.CreateCommand()
            try {
                $command.Transaction = $transaction
                $command.CommandText = @'
INSERT INTO inventory.generations (generation_id, started_at, completed_at, status)
VALUES (@generation_id, @started_at, @completed_at, 'complete')
'@
                [void] $command.Parameters.AddWithValue('generation_id', $GenerationId)
                [void] $command.Parameters.AddWithValue('started_at', $StartedAt)
                [void] $command.Parameters.AddWithValue('completed_at', [DateTimeOffset]::UtcNow)
                if ($command.ExecuteNonQuery() -ne 1) {
                    throw 'PostgreSQL generation insert failed.'
                }

                $command.Parameters.Clear()
                $command.CommandText = @'
INSERT INTO inventory.mappings (
    mapping_id, generation_id, ip_address, hostname, resource_id, ingress_path,
    evidence_source, observed_at
)
SELECT mapping_id::uuid, @generation_id, NULLIF(ip_address, '')::inet,
       NULLIF(hostname, ''), NULLIF(resource_id, ''), NULLIF(ingress_path, ''),
       evidence_source, observed_at::timestamptz
FROM jsonb_to_recordset(@rows::jsonb) AS row(
    mapping_id text, ip_address text, hostname text, resource_id text,
    ingress_path text, evidence_source text, observed_at text
)
'@
                [void] $command.Parameters.AddWithValue('generation_id', $GenerationId)
                $rowParameter = $command.Parameters.Add('rows', [NpgsqlTypes.NpgsqlDbType]::Jsonb)
                $batchSize = 500
                for ($offset = 0; $offset -lt $Mappings.Count; $offset += $batchSize) {
                    $end = [math]::Min($offset + $batchSize - 1, $Mappings.Count - 1)
                    $batch = @($Mappings[$offset..$end] | Select-Object mapping_id, ip_address, hostname,
                            resource_id, ingress_path, evidence_source, observed_at)
                    $rowParameter.Value = (ConvertTo-Json -InputObject @($batch) -Depth 5 -Compress)
                    $inserted = $command.ExecuteNonQuery()
                    if ($inserted -ne $batch.Count) {
                        throw "PostgreSQL mapping insert affected $inserted rows for a batch of $($batch.Count)."
                    }
                }

                $command.Parameters.Clear()
                $command.CommandText = @'
INSERT INTO inventory.scan_log (
    event_id, generation_id, observed_at, level, message
) VALUES (@event_id, @generation_id, @observed_at, @level, @message)
'@
                foreach ($log in $Logs) {
                    $command.Parameters.Clear()
                    [void] $command.Parameters.AddWithValue('event_id', [guid]::NewGuid())
                    [void] $command.Parameters.AddWithValue('generation_id', $GenerationId)
                    [void] $command.Parameters.AddWithValue('observed_at', $log.observed_at)
                    [void] $command.Parameters.AddWithValue('level', $log.level)
                    [void] $command.Parameters.AddWithValue('message', $log.message)
                    if ($command.ExecuteNonQuery() -ne 1) {
                        throw 'PostgreSQL scan-log insert failed.'
                    }
                }
            }
            finally {
                $command.Dispose()
            }
            $transaction.Commit()
            $committed = $true
        }
        finally {
            if (-not $committed) {
                $transaction.Rollback()
            }
            $transaction.Dispose()
        }

        $verification = $connection.CreateCommand()
        try {
            $verification.CommandText = @'
SELECT g.status, count(m.mapping_id)
FROM inventory.generations g
LEFT JOIN inventory.mappings m USING (generation_id)
WHERE g.generation_id = @generation_id
GROUP BY g.status
'@
            [void] $verification.Parameters.AddWithValue('generation_id', $GenerationId)
            $reader = $verification.ExecuteReader()
            try {
                if (-not $reader.Read() -or $reader.GetString(0) -ne 'complete' -or
                    $reader.GetInt64(1) -ne $Mappings.Count) {
                    throw 'PostgreSQL generation verification failed after commit.'
                }
            }
            finally {
                $reader.Dispose()
            }
        }
        finally {
            $verification.Dispose()
        }
    }
    finally {
        $connection.Dispose()
    }
}

function Invoke-InventoryScan {
    param(
        [string[]] $ManagementGroupIdList,
        [string] $ArmEndpoint,
        [string] $DnsOverHttpsUrl,
        [int] $DnsParallelism,
        [int] $MaxHostNames,
        [string] $PostgresHost,
        [string] $PostgresDatabase,
        [string] $PostgresTokenResource,
        [string] $IdentityName,
        [switch] $SkipDatabasePublish
    )

    $startedAt = [DateTimeOffset]::UtcNow
    $generationId = [guid]::NewGuid()
    $observedAt = $startedAt
    $mappingIndex = [System.Collections.Generic.Dictionary[string, object]]::new(
        [System.StringComparer]::OrdinalIgnoreCase)
    $logs = [System.Collections.Generic.List[object]]::new()
    $managementGroups = [System.Collections.Generic.Dictionary[string, object]]::new(
        [System.StringComparer]::OrdinalIgnoreCase)

    # 每次扫描先验证管理组作用域并拒绝 Tenant Root，再收集 Resource Graph 和 ARM/DNS 证据。
    foreach ($managementGroupId in $ManagementGroupIdList) {
        $metadata = Invoke-ArmRequest -ArmEndpoint $ArmEndpoint `
            -Uri "/providers/Microsoft.Management/managementGroups/${managementGroupId}?api-version=2021-04-01"
        $tenantIdText = [string] (Get-ObjectValue $metadata @('properties', 'tenantId'))
        $tenantId = [guid]::Empty
        if ([string] (Get-ObjectValue $metadata @('name')) -ine $managementGroupId -or
            -not [guid]::TryParseExact($tenantIdText, 'D', [ref] $tenantId) -or $tenantId -eq [guid]::Empty) {
            throw 'Cannot verify management group identity and Tenant Root protection.'
        }
        if ($managementGroupId -ieq $tenantId.ToString('D')) {
            throw 'Tenant Root management group scanning is prohibited.'
        }
        $managementGroups[$managementGroupId] = [PSCustomObject]@{
            ManagementGroupId = [string] $metadata.name
            DisplayName = [string] (Get-ObjectValue $metadata @('properties', 'displayName'))
            TenantId = $tenantIdText
        }
    }

    $expectedSubscriptions = @(Get-ManagementGroupSubscriptionIds -ArmEndpoint $ArmEndpoint `
            -ManagementGroupIdList $ManagementGroupIdList)
    if ($expectedSubscriptions.Count -eq 0) {
        throw 'No descendant subscriptions were returned for the requested management groups; refusing to publish an empty inventory scope.'
    }
    $visibleSubscriptions = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($row in @(Invoke-ResourceGraph -ArmEndpoint $ArmEndpoint -ManagementGroupIdList $ManagementGroupIdList `
                -Query $script:SubscriptionCoverageQuery)) {
        $subscription = [guid]::Empty
        if (-not [guid]::TryParseExact([string] (Get-ObjectValue $row @('subscriptionId')), 'D', [ref] $subscription) -or
            $subscription -eq [guid]::Empty -or [string] (Get-ObjectValue $row @('id')) -ine "/subscriptions/$subscription") {
            throw 'Resource Graph returned an invalid subscription container.'
        }
        [void] $visibleSubscriptions.Add($subscription.ToString('D'))
    }
    $expectedSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    $expectedSet.UnionWith([string[]] $expectedSubscriptions)
    if (-not $expectedSet.SetEquals($visibleSubscriptions)) {
        $missing = @($expectedSubscriptions | Where-Object { -not $visibleSubscriptions.Contains($_) })
        $unexpected = @($visibleSubscriptions | Where-Object { -not $expectedSet.Contains($_) } | Sort-Object)
        $missingSample = ($missing | Select-Object -First 10) -join ', '
        $unexpectedSample = ($unexpected | Select-Object -First 10) -join ', '
        throw "Management group subscription coverage mismatch. Missing: $($missing.Count) [$missingSample]; unexpected: $($unexpected.Count) [$unexpectedSample]. No inventory generation was published."
    }

    $data = [ordered]@{}
    foreach ($name in $script:Queries.Keys) {
        $data[$name] = @(Invoke-ResourceGraph -ArmEndpoint $ArmEndpoint `
                -ManagementGroupIdList $ManagementGroupIdList -Query $script:Queries[$name])
        foreach ($row in $data[$name]) {
            if (-not $expectedSet.Contains([string] (Get-ObjectValue $row @('subscriptionId')))) {
                throw "Resource Graph $name returned a resource outside the verified subscription scope; no inventory generation was published."
            }
        }
        Write-Output "Resource Graph $name returned $($data[$name].Count) rows."
    }

    $ownerIndex = [System.Collections.Generic.Dictionary[string, object]]::new(
        [System.StringComparer]::OrdinalIgnoreCase)
    foreach ($owner in $data.Owners) {
        foreach ($reference in @(Find-PublicIpReference $owner.properties)) {
            $key = ([string] $reference.PublicIpId).ToLowerInvariant()
            if (-not $ownerIndex.ContainsKey($key)) {
                $ownerIndex[$key] = [System.Collections.Generic.List[object]]::new()
            }
            $ownerIndex[$key].Add([PSCustomObject]@{
                    SubscriptionId = [string] $owner.subscriptionId
                    ResourceId = [string] $owner.id
                    ResourceType = [string] $owner.type
                    ResourceName = [string] $owner.name
                    IngressPath = [string] $reference.Path
                })
        }
    }

    $vmOwnerIndex = [System.Collections.Generic.Dictionary[string, object]]::new(
        [System.StringComparer]::OrdinalIgnoreCase)
    foreach ($vmInterface in $data.VmInterfaces) {
        $nicId = ([string] $vmInterface.nicId).ToLowerInvariant()
        if (-not $vmOwnerIndex.ContainsKey($nicId)) {
            $vmOwnerIndex[$nicId] = [System.Collections.Generic.List[object]]::new()
        }
        $vmOwnerIndex[$nicId].Add($vmInterface)
    }

    $publicIpIndex = [System.Collections.Generic.Dictionary[string, string]]::new(
        [System.StringComparer]::OrdinalIgnoreCase)
    foreach ($address in $data.PublicIps) {
        $resourceType = [string] $address.type
        if ($resourceType -ieq 'microsoft.network/publicipaddresses' -and $address.ipAddress -and
            (Test-IpAddress ([string] $address.ipAddress)) -and
            -not (Test-PrivateIpAddress ([string] $address.ipAddress))) {
            $publicIpIndex[[string] $address.id] = [string] $address.ipAddress
        }
        $ips = [System.Collections.Generic.List[string]]::new()
        foreach ($scalar in @(Expand-StringValue $address.allocatedAddresses '$.allocatedAddresses')) {
            $candidate = $scalar.Value
            if (Test-IpAddress (($candidate -split '/')[0])) {
                $ips.Add($candidate)
            }
        }
        foreach ($direct in @($address.ipAddress, $address.prefix)) {
            if ($direct) {
                $ips.Add([string] $direct)
            }
        }
        $hostName = if ($address.fqdn) { ConvertTo-HostName ([string] $address.fqdn) } else { $null }
        foreach ($ip in @($ips | Select-Object -Unique)) {
            Add-InventoryMapping -Index $mappingIndex `
                -SubscriptionId ([string] $address.subscriptionId) `
                -ResourceId ([string] $address.id) `
                -ResourceType $resourceType `
                -ResourceName ([string] $address.name) `
                -IpAddress $ip -HostName $hostName `
                -IngressPath 'ResourceGraph.properties.ipAddress' `
                -EvidenceSource $(if ($resourceType -ieq 'microsoft.network/publicipprefixes') {
                        'arg-public-ip-prefix'
                    }
                    else {
                        'arg-public-ip-resource'
                    }) -ObservedAt $observedAt
            if ($ownerIndex.ContainsKey(([string] $address.id).ToLowerInvariant())) {
                foreach ($owner in $ownerIndex[([string] $address.id).ToLowerInvariant()]) {
                    Add-InventoryMapping -Index $mappingIndex `
                        -SubscriptionId $owner.SubscriptionId `
                        -ResourceId $owner.ResourceId `
                        -ResourceType $owner.ResourceType `
                        -ResourceName $owner.ResourceName `
                        -IpAddress $ip -HostName $hostName `
                        -IngressPath $owner.IngressPath `
                        -EvidenceSource 'arg-public-ip-owner' -ObservedAt $observedAt
                    Add-VirtualMachineOwnerMappings -Index $mappingIndex `
                        -VmOwnerIndex $vmOwnerIndex -NicOwner $owner `
                        -IpAddress $ip -HostName $hostName -ObservedAt $observedAt
                }
            }
            elseif ($address.attachmentId) {
                Add-InventoryMapping -Index $mappingIndex `
                    -SubscriptionId ([string] $address.subscriptionId) `
                    -ResourceId ([string] $address.attachmentId) `
                    -ResourceType 'attachment' `
                    -ResourceName ([System.IO.Path]::GetFileName(([string] $address.attachmentId).Replace('/', '\'))) `
                    -IpAddress $ip -HostName $hostName `
                    -IngressPath 'properties.ipConfiguration.id' `
                    -EvidenceSource 'arg-public-ip-attachment' -ObservedAt $observedAt
            }
        }
    }

    foreach ($gateway in $data.Owners) {
        if ($gateway.type -ieq 'microsoft.network/applicationgateways') {
            Add-ApplicationGatewayListenerMappings -Index $mappingIndex `
                -PublicIpIndex $publicIpIndex -Gateway $gateway -ObservedAt $observedAt
        }
    }

    $hostCandidates = [System.Collections.Generic.Dictionary[string, object]]::new(
        [System.StringComparer]::OrdinalIgnoreCase)
    $endpointCount = 0
    foreach ($endpoint in $data.Endpoints) {
        if ([string] $endpoint.publicNetworkAccess -ieq 'Disabled') {
            continue
        }
        $hosts = [System.Collections.Generic.List[string]]::new()
        foreach ($scalar in @(Expand-StringValue $endpoint.endpointValues '$.endpointValues')) {
            foreach ($part in @($scalar.Value -split '[,;]\s*')) {
                $hostName = ConvertTo-HostName $part
                if ($hostName -and -not $hosts.Contains($hostName)) {
                    $hosts.Add($hostName)
                    $candidate = [PSCustomObject]@{
                        SubscriptionId = [string] $endpoint.subscriptionId
                        ResourceId = [string] $endpoint.id
                        ResourceType = [string] $endpoint.type
                        ResourceName = [string] $endpoint.name
                        IngressPath = $scalar.Path
                    }
                    Add-Candidate -Candidates $hostCandidates -HostName $hostName -Candidate $candidate
                    Add-InventoryMapping -Index $mappingIndex `
                        -SubscriptionId $candidate.SubscriptionId `
                        -ResourceId $candidate.ResourceId `
                        -ResourceType $candidate.ResourceType `
                        -ResourceName $candidate.ResourceName `
                        -IpAddress $null -HostName $hostName `
                        -IngressPath $candidate.IngressPath `
                        -EvidenceSource (Get-EndpointEvidenceSource `
                            -Endpoint $endpoint `
                            -EvidenceKind 'endpoint-hostname') `
                        -ObservedAt $observedAt
                }
            }
        }
        $platformIps = [System.Collections.Generic.List[string]]::new()
        foreach ($scalar in @(Expand-StringValue $endpoint.platformIpValues '$.platformIpValues')) {
            foreach ($value in @($scalar.Value -split '[,\s;]+' | Where-Object { $_ })) {
                if ((Test-IpAddress $value) -and -not (Test-PrivateIpAddress $value) -and
                    -not $platformIps.Contains($value)) {
                    $platformIps.Add($value)
                }
            }
        }
        foreach ($ip in $platformIps) {
            Add-InventoryMapping -Index $mappingIndex `
                -SubscriptionId ([string] $endpoint.subscriptionId) `
                -ResourceId ([string] $endpoint.id) `
                -ResourceType ([string] $endpoint.type) `
                -ResourceName ([string] $endpoint.name) `
                -IpAddress $ip `
                -HostName ($hosts | Select-Object -First 1) `
                -IngressPath 'ResourceGraph.platformIpValues' `
                -EvidenceSource (Get-EndpointEvidenceSource `
                    -Endpoint $endpoint `
                    -EvidenceKind 'platform-ip') `
                -ObservedAt $observedAt
        }
        if ($hosts.Count -gt 0 -or $platformIps.Count -gt 0) {
            $endpointCount++
        }
    }

    foreach ($zone in $data.DnsZones) {
        $recordSets = @(Get-ArmList -ArmEndpoint $ArmEndpoint `
                -Uri "$($zone.id)/recordsets?api-version=2018-05-01")
        foreach ($recordSet in $recordSets) {
            $type = ([string] $recordSet.type -split '/')[-1].ToUpperInvariant()
            if ($type -notin @('A', 'AAAA', 'CNAME')) {
                continue
            }
            $properties = $recordSet.properties
            $fqdn = ([string] (Get-ObjectValue $properties @('fqdn'))).TrimEnd('.').ToLowerInvariant()
            if (-not $fqdn) {
                continue
            }
            $targetResourceId = [string] (Get-ObjectValue $properties @('targetResource', 'id'))
            $resourceId = if ($targetResourceId) { $targetResourceId } else { [string] $zone.id }
            $candidate = [PSCustomObject]@{
                SubscriptionId = [string] $zone.subscriptionId
                ResourceId = $resourceId
                ResourceType = if ($targetResourceId) { 'dns-alias-target' } else { [string] $zone.type }
                ResourceName = if ($targetResourceId) { [string] (($targetResourceId -split '/')[-1]) } else { [string] $zone.name }
                IngressPath = [string] $recordSet.id
            }
            Add-Candidate -Candidates $hostCandidates -HostName $fqdn -Candidate $candidate
            $recordIps = @(
                @(Get-ObjectValue $properties @('ARecords') | ForEach-Object {
                        Get-ObjectValue $_ @('ipv4Address')
                    })
                @(Get-ObjectValue $properties @('AAAARecords') | ForEach-Object {
                        Get-ObjectValue $_ @('ipv6Address')
                    })
            ) | Where-Object { $_ }
            foreach ($ip in $recordIps) {
                Add-InventoryMapping -Index $mappingIndex `
                    -SubscriptionId $candidate.SubscriptionId `
                    -ResourceId $candidate.ResourceId `
                    -ResourceType $candidate.ResourceType `
                    -ResourceName $candidate.ResourceName `
                    -IpAddress ([string] $ip) -HostName $fqdn `
                    -IngressPath $candidate.IngressPath `
                    -EvidenceSource 'azure-dns-zone-record' -ObservedAt $observedAt
            }
            if ($recordIps.Count -eq 0) {
                Add-InventoryMapping -Index $mappingIndex `
                    -SubscriptionId $candidate.SubscriptionId `
                    -ResourceId $candidate.ResourceId `
                    -ResourceType $candidate.ResourceType `
                    -ResourceName $candidate.ResourceName `
                    -IpAddress $null -HostName $fqdn `
                    -IngressPath $candidate.IngressPath `
                    -EvidenceSource 'azure-dns-zone-record' -ObservedAt $observedAt
            }
        }
    }

    $hostNames = @($hostCandidates.Keys | Sort-Object)
    if ($hostNames.Count -gt $MaxHostNames) {
        throw "Inventory requires resolving $($hostNames.Count) host names, exceeding MaxHostNames $MaxHostNames."
    }
    $dnsErrors = 0
    $dnsGaps = 0
    if ($hostNames.Count -gt 0) {
        $dnsResults = @(Resolve-InventoryHostName -HostNames $hostNames `
                -DnsOverHttpsUrl $DnsOverHttpsUrl -Parallelism $DnsParallelism)
        foreach ($result in $dnsResults) {
            if ($result.Error) {
                $dnsErrors++
                continue
            }
            $resolvedCandidates = [System.Collections.Generic.List[object]]::new()
            if ($hostCandidates.ContainsKey($result.HostName)) {
                foreach ($candidate in $hostCandidates[$result.HostName]) {
                    $resolvedCandidates.Add($candidate)
                }
            }
            foreach ($cname in $result.Cnames) {
                if ($hostCandidates.ContainsKey($cname)) {
                    foreach ($candidate in $hostCandidates[$cname]) {
                        $resolvedCandidates.Add($candidate)
                    }
                }
            }
            if ($result.Addresses.Count -eq 0) {
                $dnsGaps++
            }
            foreach ($ip in $result.Addresses) {
                if (Test-PrivateIpAddress $ip) {
                    $dnsGaps++
                    continue
                }
                foreach ($candidate in @($resolvedCandidates | Select-Object -Unique)) {
                    Add-InventoryMapping -Index $mappingIndex `
                        -SubscriptionId $candidate.SubscriptionId `
                        -ResourceId $candidate.ResourceId `
                        -ResourceType $candidate.ResourceType `
                        -ResourceName $candidate.ResourceName `
                        -IpAddress $ip -HostName $result.HostName `
                        -IngressPath $(if ($result.Cnames) {
                                @($result.HostName) + @($result.Cnames) -join ' -> '
                            }
                            else {
                                $candidate.IngressPath
                            }) `
                        -EvidenceSource $result.Resolver -ObservedAt $observedAt
                }
            }
        }
    }
    if ($dnsErrors -gt 0) {
        throw "DNS resolution failed for $dnsErrors of $($hostNames.Count) host names; no inventory generation was published."
    }

    # 所有收集步骤成功后才进入数据库事务，确保失败不会发布不完整代次。
    $mappings = @($mappingIndex.Values | Sort-Object subscription_id, ip_address, hostname, resource_id, evidence_source)
    $summary = [ordered]@{
        generationId = $generationId
        startedAt = $startedAt.ToString('o')
        completedAt = [DateTimeOffset]::UtcNow.ToString('o')
        managementGroups = @($managementGroups.Keys)
        subscriptionCoverage = [ordered]@{ expected = $expectedSet.Count; visible = $visibleSubscriptions.Count }
        graphRows = [ordered]@{}
        endpointResources = $endpointCount
        hostNames = $hostNames.Count
        dnsGaps = $dnsGaps
        mappings = $mappings.Count
        uniqueIps = @($mappings | Where-Object { $_.ip_address } |
                ForEach-Object ip_address | Select-Object -Unique).Count
    }
    foreach ($name in $data.Keys) {
        $summary.graphRows[$name] = $data[$name].Count
    }
    $logs.Add([PSCustomObject]@{
            observed_at = [DateTimeOffset]::UtcNow
            level = 'info'
            message = $summary | ConvertTo-Json -Depth 8 -Compress
        })
    if ($dnsGaps -gt 0) {
        $logs.Add([PSCustomObject]@{
                observed_at = [DateTimeOffset]::UtcNow
                level = 'warning'
                message = "DNS returned no public address for $dnsGaps host/address result(s)."
            })
    }

    if (-not $SkipDatabasePublish) {
        Publish-InventoryGeneration -PostgresHost $PostgresHost `
            -PostgresDatabase $PostgresDatabase `
            -PostgresTokenResource $PostgresTokenResource `
            -IdentityName $IdentityName `
            -GenerationId $generationId `
            -StartedAt $startedAt `
            -Mappings $mappings `
            -Logs $logs.ToArray()
        Write-Output "Published complete inventory generation $generationId with $($mappings.Count) mappings."
    }
    $summary | ConvertTo-Json -Depth 8 -Compress
}

function Assert-RunbookCondition {
    param(
        [bool] $Condition,
        [string] $Message
    )

    if (-not $Condition) {
        throw "Self-test failed: $Message"
    }
}

function Invoke-RunbookSelfTest {
    $ids = @(ConvertTo-ManagementGroupIdList 'production-platform, production-apps')
    Assert-RunbookCondition ($ids.Count -eq 2) 'management group IDs should be split and retained.'
    $invalid = $false
    try {
        [void] (ConvertTo-ManagementGroupIdList '/providers/Microsoft.Management/managementGroups/production')
    }
    catch {
        $invalid = $true
    }
    Assert-RunbookCondition $invalid 'invalid management group IDs should be rejected.'
    Assert-RunbookCondition ((ConvertTo-HostName 'https://Example.CHINACLOUDAPI.CN/path') -eq 'example.chinacloudapi.cn') 'URL hosts should be normalized.'
    Assert-RunbookCondition (Test-PrivateIpAddress '10.0.0.4') 'private IPv4 should be recognized.'
    Assert-RunbookCondition (-not (Test-PrivateIpAddress '1.1.1.1')) 'public IPv4 should be recognized.'

    $flattened = @(Expand-StringValue ([ordered]@{
                host = 'example.chinacloudapi.cn'
                nested = [ordered]@{ alias = 'https://alias.example.chinacloudapi.cn' }
            }) '$.value')
    Assert-RunbookCondition ($flattened.Count -eq 2) 'nested endpoint strings should be flattened.'

    $index = [System.Collections.Generic.Dictionary[string, object]]::new(
        [System.StringComparer]::OrdinalIgnoreCase)
    $now = [DateTimeOffset]::UtcNow
    Add-InventoryMapping -Index $index -SubscriptionId $ids[0] -ResourceId '/resource/a' `
        -ResourceType 'type/a' -ResourceName 'a' -IpAddress '20.0.0.1' -HostName $null `
        -IngressPath 'source.a' -EvidenceSource 'arg' -ObservedAt $now
    Add-InventoryMapping -Index $index -SubscriptionId $ids[0] -ResourceId '/resource/b' `
        -ResourceType 'type/b' -ResourceName 'b' -IpAddress '20.0.0.1' -HostName $null `
        -IngressPath 'source.b' -EvidenceSource 'arg' -ObservedAt $now
    Add-InventoryMapping -Index $index -SubscriptionId $ids[0] -ResourceId '/resource/a' `
        -ResourceType 'type/a' -ResourceName 'a' -IpAddress '20.0.0.1' -HostName $null `
        -IngressPath 'source.a' -EvidenceSource 'arg' -ObservedAt $now
    Assert-RunbookCondition ($index.Count -eq 2) 'the same IP should retain multiple resource candidates without duplicate evidence.'

    $vmOwnerIndex = [System.Collections.Generic.Dictionary[string, object]]::new(
        [System.StringComparer]::OrdinalIgnoreCase)
    $nicId = '/subscriptions/example/resourceGroups/rg/providers/Microsoft.Network/networkInterfaces/nic'
    $vmOwnerIndex[$nicId] = [System.Collections.Generic.List[object]]::new()
    $vmOwnerIndex[$nicId].Add([PSCustomObject]@{
            subscriptionId = $ids[0]
            vmId = '/subscriptions/example/resourceGroups/rg/providers/Microsoft.Compute/virtualMachines/vm'
            vmName = 'vm'
        })
    Add-VirtualMachineOwnerMappings -Index $index -VmOwnerIndex $vmOwnerIndex `
        -NicOwner ([PSCustomObject]@{
            ResourceType = 'microsoft.network/networkinterfaces'
            ResourceId = $nicId
            IngressPath = 'properties.ipConfigurations[0]'
        }) -IpAddress '20.0.0.2' -HostName $null -ObservedAt $now
    Assert-RunbookCondition (
        @($index.Values | Where-Object { $_.resource_type -eq 'microsoft.compute/virtualmachines' }).Count -eq 1
    ) 'a public NIC owner should resolve to its Virtual Machine candidate.'
    $functionEndpoint = [PSCustomObject]@{
        type = 'microsoft.web/sites'
        kind = 'functionapp,linux'
    }
    Assert-RunbookCondition (
        (Get-EndpointEvidenceSource -Endpoint $functionEndpoint -EvidenceKind 'endpoint-hostname') -eq
        'arg-function-app-endpoint-hostname'
    ) 'Function App evidence should be explicitly classified.'
    $webEndpointWithoutKind = [PSCustomObject]@{
        type = 'microsoft.web/sites'
    }
    Assert-RunbookCondition (
        (Get-EndpointEvidenceSource -Endpoint $webEndpointWithoutKind -EvidenceKind 'endpoint-hostname') -eq
        'arg-web-app-endpoint-hostname'
    ) 'a Web App endpoint without kind should be classified without failing StrictMode.'
    Write-Output 'Runbook self-tests passed.'
}

if ($SelfTest) {
    Invoke-RunbookSelfTest
    return
}

$resolvedManagementGroupIds = @(ConvertTo-ManagementGroupIdList $ManagementGroupIds)
if ([string]::IsNullOrWhiteSpace($IdentityName)) {
    throw 'IdentityName is required.'
}
if (-not $SkipDatabasePublish -and [string]::IsNullOrWhiteSpace($PostgresHost)) {
    throw 'PostgresHost is required when database publication is enabled.'
}
if (-not $env:IDENTITY_ENDPOINT -or -not $env:IDENTITY_HEADER) {
    throw 'Azure Automation managed identity environment variables are required.'
}

Invoke-InventoryScan -ManagementGroupIdList $resolvedManagementGroupIds `
    -ArmEndpoint $ArmEndpoint `
    -DnsOverHttpsUrl $DnsOverHttpsUrl `
    -DnsParallelism $DnsParallelism `
    -MaxHostNames $MaxHostNames `
    -PostgresHost $PostgresHost `
    -PostgresDatabase $PostgresDatabase `
    -PostgresTokenResource $PostgresTokenResource `
    -IdentityName $IdentityName `
    -SkipDatabasePublish:$SkipDatabasePublish
