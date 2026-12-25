#Requires -Version 7

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [guid] $SubscriptionId,
    [string] $DeploymentName = 'azmcp-control-plane',
    [string] $ExpectedResourceGroupName,
    [string] $ExpectedWebAppResourceId,
    [string] $DeploymentReceiptPath,
    [string] $DatabaseVerificationPath,
    [switch] $SkipHttp,
    [switch] $SkipAutomation,
    [switch] $PassThru
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$checks = [Collections.Generic.List[object]]::new()

function Add-Check {
    param(
        [Parameter(Mandatory)]
        [ValidateSet('PASS', 'WARN', 'FAIL')]
        [string] $Status,
        [Parameter(Mandatory)]
        [string] $Area,
        [Parameter(Mandatory)]
        [string] $Check,
        [string] $Expected = '',
        [string] $Actual = '',
        [string] $Message = ''
    )

    $checks.Add([pscustomobject]@{
        Status = $Status
        Area = $Area
        Check = $Check
        Expected = $Expected
        Actual = $Actual
        Message = $Message
    })
}

function Invoke-AzJson {
    param([Parameter(Mandatory)][string[]] $ArgumentList)

    $azCommand = Get-Command az -ErrorAction Stop
    $output = @(& $azCommand @ArgumentList 2>&1)
    if ($azCommand.CommandType -eq 'Application' -and $LASTEXITCODE -ne 0) {
        throw "Azure CLI failed: az $($ArgumentList -join ' ')`n$($output -join [Environment]::NewLine)"
    }
    ($output -join [Environment]::NewLine) | ConvertFrom-Json -Depth 100
}

function Get-OutputValue {
    param([Parameter(Mandatory)] $Deployment, [Parameter(Mandatory)][string] $Name)

    $property = $Deployment.properties.outputs.PSObject.Properties[$Name]
    if ($null -eq $property) { return $null }
    $property.Value.value
}

function Test-EqualOrdinalIgnoreCase {
    param([AllowNull()][string] $Left, [AllowNull()][string] $Right)
    [string]::Equals($Left, $Right, [StringComparison]::OrdinalIgnoreCase)
}

function ConvertTo-StrictBoolean {
    param([AllowNull()] $Value)
    if ($Value -is [bool]) { return $Value }
    if ([string] $Value -ceq 'true') { return $true }
    if ([string] $Value -ceq 'false') { return $false }
    throw "Expected a JSON boolean, found '$Value'."
}

function Get-UtcTimestampText {
    param([AllowNull()] $Value)
    if ($null -eq $Value -or [string]::IsNullOrWhiteSpace([string] $Value)) { return $null }
    ([DateTimeOffset] $Value).ToUniversalTime().ToString('o')
}

function Add-EqualityCheck {
    param(
        [Parameter(Mandatory)][string] $Area,
        [Parameter(Mandatory)][string] $Check,
        [AllowNull()][string] $Expected,
        [AllowNull()][string] $Actual,
        [string] $Message = ''
    )

    Add-Check -Status $(if (Test-EqualOrdinalIgnoreCase $Expected $Actual) { 'PASS' } else { 'FAIL' }) `
        -Area $Area -Check $Check -Expected $Expected -Actual $Actual -Message $Message
}

function Get-SettingValue {
    param([Parameter(Mandatory)][object[]] $Settings, [Parameter(Mandatory)][string] $Name)
    $match = @($Settings | Where-Object { [string] $_.name -ceq $Name })
    if ($match.Count -ne 1) { return $null }
    [string] $match[0].value
}

function Get-ResponseHeaderValue {
    param([AllowNull()] $Headers, [Parameter(Mandatory)][string] $Name)
    if ($null -eq $Headers) { return $null }
    if ($Headers -is [Collections.IDictionary]) {
        foreach ($key in $Headers.Keys) {
            if ([string]::Equals([string] $key, $Name, [StringComparison]::OrdinalIgnoreCase)) {
                return (@($Headers[$key]) -join ', ')
            }
        }
        return $null
    }
    foreach ($candidate in @($Name, $Name.Replace('-', ''))) {
        $property = $Headers.PSObject.Properties[$candidate]
        if ($null -ne $property) { return (@($property.Value) -join ', ') }
    }
    $null
}

function Complete-Report {
    param(
        [AllowNull()] $Deployment,
        [AllowNull()] $Outputs,
        [AllowNull()] $Receipt
    )

    $failures = @($checks | Where-Object Status -eq 'FAIL').Count
    $warnings = @($checks | Where-Object Status -eq 'WARN').Count
    $exitCode = if ($failures -gt 0) { 20 } elseif ($warnings -gt 0) { 10 } else { 0 }
    $report = [pscustomobject]@{
        SubscriptionId = $SubscriptionId.ToString()
        DeploymentName = $DeploymentName
        DeploymentId = if ($null -ne $Deployment) { [string] $Deployment.id } else { $null }
        Timestamp = if ($null -ne $Deployment) { Get-UtcTimestampText $Deployment.properties.timestamp } else { $null }
        CorrelationId = if ($null -ne $Deployment) { [string] $Deployment.properties.correlationId } else { $null }
        TemplateHash = if ($null -ne $Deployment) { [string] $Deployment.properties.templateHash } else { $null }
        ExitCode = $exitCode
        Passed = @($checks | Where-Object Status -eq 'PASS').Count
        Warnings = $warnings
        Failures = $failures
        Checks = @($checks)
        Receipt = $Receipt
    }

    if ($PassThru) {
        return $report
    }

    $checks | Format-Table Status, Area, Check, Expected, Actual -AutoSize | Out-Host
    Write-Host "`nPASS=$($report.Passed) WARN=$warnings FAIL=$failures EXIT=$exitCode"
    if ($exitCode -eq 10) { Write-Warning 'Deployment checks completed with warnings.' }
    if ($exitCode -eq 20) { Write-Error 'Deployment checks found blocking mismatches.' -ErrorAction Continue }
    exit $exitCode
}

if (-not (Get-Command az -ErrorAction SilentlyContinue)) {
    Add-Check FAIL Prerequisite AzureCLI -Expected 'az available' -Actual 'not found'
    Complete-Report
    return
}

$deployment = $null
$outputs = $null
$receipt = $null
try {
    $cloud = Invoke-AzJson -ArgumentList @('cloud', 'show', '--output', 'json', '--only-show-errors')
    Add-EqualityCheck -Area Context -Check Cloud -Expected 'AzureChinaCloud' -Actual ([string] $cloud.name)

    $account = Invoke-AzJson -ArgumentList @('account', 'show', '--subscription', $SubscriptionId.ToString(), '--output', 'json', '--only-show-errors')
    Add-EqualityCheck -Area Context -Check Subscription -Expected $SubscriptionId.ToString() -Actual ([string] $account.id)

    $deployment = Invoke-AzJson -ArgumentList @(
        'deployment', 'sub', 'show',
        '--subscription', $SubscriptionId.ToString(),
        '--name', $DeploymentName,
        '--output', 'json', '--only-show-errors'
    )
    $expectedDeploymentId = "/subscriptions/$SubscriptionId/providers/Microsoft.Resources/deployments/$DeploymentName"
    Add-EqualityCheck -Area Deployment -Check DeploymentId -Expected $expectedDeploymentId -Actual ([string] $deployment.id)
    Add-EqualityCheck -Area Deployment -Check ProvisioningState -Expected 'Succeeded' -Actual ([string] $deployment.properties.provisioningState)

    $requiredOutputs = @(
        'subscriptionId', 'resourceGroupName', 'webAppName', 'webAppHostName', 'webAppResourceId',
        'webAppPrincipalId', 'mcpEndpoint', 'protectedResourceMetadataUrl', 'healthEndpoint',
        'postgresResourceId', 'postgresHost', 'postgresDatabaseName', 'postgresPrincipalName',
        'automationAccountResourceId', 'scannerRunbookName', 'scannerIdentityPrincipalId'
    )
    $missingOutputs = @($requiredOutputs | Where-Object { [string]::IsNullOrWhiteSpace([string] (Get-OutputValue $deployment $_)) })
    Add-Check -Status $(if ($missingOutputs.Count -eq 0) { 'PASS' } else { 'FAIL' }) `
        -Area Deployment -Check RequiredOutputs -Expected ($requiredOutputs -join ',') `
        -Actual $(if ($missingOutputs.Count -eq 0) { 'all present' } else { "missing: $($missingOutputs -join ',')" })

    $outputs = [ordered]@{}
    foreach ($name in $requiredOutputs) { $outputs[$name] = Get-OutputValue $deployment $name }
    Add-EqualityCheck -Area Deployment -Check OutputSubscription -Expected $SubscriptionId.ToString() -Actual ([string] $outputs.subscriptionId)
    if ($ExpectedResourceGroupName) {
        Add-EqualityCheck -Area Deployment -Check ResourceGroup -Expected $ExpectedResourceGroupName -Actual ([string] $outputs.resourceGroupName)
    }
    if ($ExpectedWebAppResourceId) {
        Add-EqualityCheck -Area Deployment -Check ExpectedWebApp -Expected $ExpectedWebAppResourceId -Actual ([string] $outputs.webAppResourceId)
    }

    $receipt = [ordered]@{
        subscriptionId = $SubscriptionId.ToString()
        deploymentName = $DeploymentName
        deploymentId = [string] $deployment.id
        timestamp = Get-UtcTimestampText $deployment.properties.timestamp
        correlationId = [string] $deployment.properties.correlationId
        templateHash = [string] $deployment.properties.templateHash
        provisioningState = [string] $deployment.properties.provisioningState
        outputs = $outputs
    }
    if ([string]::IsNullOrWhiteSpace($DeploymentReceiptPath)) {
        Add-Check WARN Deployment Receipt -Expected 'create-only receipt file' -Actual 'not requested' `
            -Message 'The deployment name and ID identify a reusable deployment record, not one immutable deployment occurrence.'
    }
    elseif (Test-Path -LiteralPath $DeploymentReceiptPath) {
        Add-Check FAIL Deployment Receipt -Expected 'new path' -Actual 'path already exists' `
            -Message 'The checker refuses to overwrite an earlier deployment receipt.'
    }
    else {
        $parent = Split-Path -Parent $DeploymentReceiptPath
        if ($parent -and -not (Test-Path -LiteralPath $parent -PathType Container)) {
            [void] (New-Item -ItemType Directory -Path $parent)
        }
        [IO.File]::WriteAllText(
            [IO.Path]::GetFullPath($DeploymentReceiptPath),
            ($receipt | ConvertTo-Json -Depth 20) + "`n",
            [Text.UTF8Encoding]::new($false))
        Add-Check PASS Deployment Receipt -Expected 'create-only receipt file' -Actual ([IO.Path]::GetFullPath($DeploymentReceiptPath))
    }

    if ($missingOutputs.Count -eq 0) {
        $webApp = Invoke-AzJson -ArgumentList @(
            'webapp', 'show', '--subscription', $SubscriptionId.ToString(),
            '--resource-group', [string] $outputs.resourceGroupName,
            '--name', [string] $outputs.webAppName,
            '--output', 'json', '--only-show-errors'
        )
        Add-EqualityCheck -Area AppService -Check ResourceId -Expected ([string] $outputs.webAppResourceId) -Actual ([string] $webApp.id)
        Add-EqualityCheck -Area AppService -Check PrincipalId -Expected ([string] $outputs.webAppPrincipalId) -Actual ([string] $webApp.identity.principalId)
        Add-EqualityCheck -Area AppService -Check HostName -Expected ([string] $outputs.webAppHostName) -Actual ([string] $webApp.defaultHostName)
        Add-EqualityCheck -Area AppService -Check State -Expected 'Running' -Actual ([string] $webApp.state)
        Add-EqualityCheck -Area AppService -Check HttpsOnly -Expected 'True' -Actual ([string] [bool] $webApp.httpsOnly)

        $webConfig = Invoke-AzJson -ArgumentList @(
            'webapp', 'config', 'show', '--subscription', $SubscriptionId.ToString(),
            '--resource-group', [string] $outputs.resourceGroupName,
            '--name', [string] $outputs.webAppName,
            '--output', 'json', '--only-show-errors'
        )
        Add-EqualityCheck -Area AppService -Check AlwaysOn -Expected 'True' -Actual ([string] [bool] $webConfig.alwaysOn)
        Add-EqualityCheck -Area AppService -Check HealthCheckPath -Expected '/health' -Actual ([string] $webConfig.healthCheckPath)
        Add-EqualityCheck -Area AppService -Check DotNetVersion -Expected 'v10.0' -Actual ([string] $webConfig.netFrameworkVersion)

        $appSettings = @(Invoke-AzJson -ArgumentList @(
            'webapp', 'config', 'appsettings', 'list', '--subscription', $SubscriptionId.ToString(),
            '--resource-group', [string] $outputs.resourceGroupName,
            '--name', [string] $outputs.webAppName,
            '--output', 'json', '--only-show-errors'
        ))
        $expectedIsolationEnabled = ([bool] $deployment.properties.parameters.isolationEnabled.value).ToString().ToLowerInvariant()
        $expectedWorkerEnabled = ([bool] $deployment.properties.parameters.isolationWorkerEnabled.value).ToString().ToLowerInvariant()
        foreach ($setting in @(
                @{ Name = 'AzureAuth__Cloud'; Expected = 'AzureChina' },
            @{ Name = 'Isolation__Enabled'; Expected = $expectedIsolationEnabled },
            @{ Name = 'Isolation__WorkerEnabled'; Expected = $expectedWorkerEnabled },
                @{ Name = 'Isolation__PostgresHost'; Expected = [string] $outputs.postgresHost },
                @{ Name = 'Isolation__PostgresDatabase'; Expected = [string] $outputs.postgresDatabaseName },
                @{ Name = 'Isolation__PostgresUsername'; Expected = [string] $outputs.postgresPrincipalName }
            )) {
            Add-EqualityCheck -Area AppSettings -Check $setting.Name -Expected $setting.Expected `
                -Actual (Get-SettingValue $appSettings $setting.Name)
        }
        $protectedIds = @(
            $appSettings |
                Where-Object { [string] $_.name -like 'Isolation__ProtectedResourceIds__*' } |
                ForEach-Object { ([string] $_.value).TrimEnd('/').ToLowerInvariant() }
        )
        foreach ($protected in @(
                [string] $outputs.webAppResourceId,
                [string] $outputs.postgresResourceId,
                [string] $outputs.automationAccountResourceId
            )) {
            $normalized = $protected.TrimEnd('/').ToLowerInvariant()
            Add-Check -Status $(if ($protectedIds -ccontains $normalized) { 'PASS' } else { 'FAIL' }) `
                -Area AppSettings -Check "Protected:$($protected -split '/' | Select-Object -Last 1)" `
                -Expected 'present' -Actual $(if ($protectedIds -ccontains $normalized) { 'present' } else { 'missing' })
        }

        if ($SkipHttp) {
            Add-Check WARN HTTP Endpoints -Expected 'health, metadata and anonymous MCP challenge checked' -Actual 'skipped'
        }
        else {
            foreach ($endpoint in @(
                    @{ Name = 'Health'; Uri = [string] $outputs.healthEndpoint; Code = 200; Method = 'Get' },
                    @{ Name = 'ProtectedMetadata'; Uri = [string] $outputs.protectedResourceMetadataUrl; Code = 200; Method = 'Get' },
                    @{ Name = 'AnonymousMcp'; Uri = [string] $outputs.mcpEndpoint; Code = 401; Method = 'Post' }
                )) {
                try {
                    $request = @{
                        Uri = $endpoint.Uri
                        Method = $endpoint.Method
                        MaximumRedirection = 0
                        SkipHttpErrorCheck = $true
                        TimeoutSec = 20
                    }
                    if ($endpoint.Name -eq 'AnonymousMcp') {
                        $request.ContentType = 'application/json'
                        $request.Headers = @{ 'Mcp-Method' = 'tools/list' }
                        $request.Body = '{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}'
                    }
                    $response = Invoke-WebRequest @request
                    $statusMatches = [int] $response.StatusCode -eq $endpoint.Code
                    $challengeMatches = $endpoint.Name -ne 'AnonymousMcp' -or
                        -not [string]::IsNullOrWhiteSpace((Get-ResponseHeaderValue $response.Headers 'WWW-Authenticate'))
                    Add-Check -Status $(if ($statusMatches -and $challengeMatches) { 'PASS' } else { 'FAIL' }) `
                        -Area HTTP -Check $endpoint.Name -Expected $(if ($endpoint.Name -eq 'AnonymousMcp') { '401 + WWW-Authenticate' } else { [string] $endpoint.Code }) `
                        -Actual $(if ($endpoint.Name -eq 'AnonymousMcp') { "$($response.StatusCode) + challenge=$challengeMatches" } else { [string] $response.StatusCode })
                }
                catch {
                    $status = if ([string] $webApp.publicNetworkAccess -eq 'Disabled') { 'WARN' } else { 'FAIL' }
                    Add-Check -Status $status -Area HTTP -Check $endpoint.Name -Expected ([string] $endpoint.Code) `
                        -Actual 'unreachable' -Message $_.Exception.Message
                }
            }
        }

        if ($SkipAutomation) {
            Add-Check WARN Automation Runbook -Expected 'published runbook and schedule drift checked' -Actual 'skipped'
        }
        else {
            try {
                $automationId = ([string] $outputs.automationAccountResourceId).TrimEnd('/')
                $runbookName = [string] $outputs.scannerRunbookName
                $escapedRunbookName = [uri]::EscapeDataString($runbookName)
                $runbook = Invoke-AzJson -ArgumentList @('rest', '--method', 'get', '--url', "$automationId/runbooks/$escapedRunbookName`?api-version=2024-10-23", '--output', 'json', '--only-show-errors')
                Add-EqualityCheck -Area Automation -Check RunbookState -Expected 'Published' -Actual ([string] $runbook.properties.state)

                $jobSchedules = Invoke-AzJson -ArgumentList @('rest', '--method', 'get', '--url', "$automationId/jobSchedules?api-version=2024-10-23", '--output', 'json', '--only-show-errors')
                $links = @($jobSchedules.value | Where-Object { [string] $_.properties.runbook.name -ceq $runbookName })
                $scheduleEnabled = [bool] $deployment.properties.parameters.enableScannerSchedule.value
                if (-not $scheduleEnabled -and $links.Count -gt 0) {
                    Add-Check WARN Automation ScheduleDrift -Expected 'no jobSchedule link when deployment parameter is false' -Actual "$($links.Count) link(s)"
                }
                else {
                    Add-Check PASS Automation ScheduleDrift -Expected $(if ($scheduleEnabled) { 'configured by deployment' } else { 'no link' }) -Actual "$($links.Count) link(s)"
                }
            }
            catch {
                Add-Check WARN Automation Runbook -Expected 'published and schedule drift readable' -Actual 'not verified' -Message $_.Exception.Message
            }
        }
    }
}
catch {
    Add-Check FAIL Execution AzureRead -Expected 'all Azure reads succeed' -Actual 'read failed' -Message $_.Exception.Message
}

if ([string]::IsNullOrWhiteSpace($DatabaseVerificationPath)) {
    Add-Check WARN PostgreSQL Schema008 -Expected 'saved 008 verification evidence' -Actual 'not supplied' `
        -Message 'Require verified_version=008, waf_check_validated=true, control_can_update_waf_reconciliation=false, and UPGRADED or UP_TO_DATE before starting the current worker.'
}
elseif (-not (Test-Path -LiteralPath $DatabaseVerificationPath -PathType Leaf)) {
    Add-Check FAIL PostgreSQL Schema008 -Expected 'verification JSON file' -Actual 'file not found'
}
else {
    try {
        $database = Get-Content -LiteralPath $DatabaseVerificationPath -Raw | ConvertFrom-Json
        $wafValidated = ConvertTo-StrictBoolean $database.waf_check_validated
        $controlCanUpdate = ConvertTo-StrictBoolean $database.control_can_update_waf_reconciliation
        $valid = [string] $database.verified_version -ceq '008' -and
            $wafValidated -and
            -not $controlCanUpdate -and
            [string] $database.result -in @('UPGRADED', 'UP_TO_DATE')
        Add-Check -Status $(if ($valid) { 'PASS' } else { 'FAIL' }) -Area PostgreSQL -Check Schema008 `
            -Expected '008; validated; control update=false; UPGRADED|UP_TO_DATE' `
            -Actual "version=$($database.verified_version); validated=$($database.waf_check_validated); controlUpdate=$($database.control_can_update_waf_reconciliation); result=$($database.result)"
    }
    catch {
        Add-Check FAIL PostgreSQL Schema008 -Expected 'valid verification JSON' -Actual 'parse failed' -Message $_.Exception.Message
    }
}

Complete-Report -Deployment $deployment -Outputs $outputs -Receipt $receipt
