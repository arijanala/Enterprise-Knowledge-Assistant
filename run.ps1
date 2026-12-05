[CmdletBinding()]
param(
    [string]$OpenCodeModel,
    [string]$OpenCodeExecutable,
    [switch]$Stop,
    [switch]$StopInfrastructure,
    [switch]$SkipInfrastructure,
    [switch]$SkipBuild,
    [switch]$SkipMigration,
    [ValidateRange(30, 1800)]
    [int]$ReadyTimeoutSeconds = 600
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
$ProjectRoot = $PSScriptRoot
$RunDirectory = Join-Path $ProjectRoot 'data/run'
$ProcessFile = Join-Path $RunDirectory 'processes.json'
$ComposeFile = Join-Path $ProjectRoot 'infrastructure/docker-compose.yml'
$ApiUrl = 'http://localhost:5224'
$WorkerUrl = 'http://localhost:5225'

function Assert-NativeSuccess([string]$Operation) {
    if ($LASTEXITCODE -ne 0) { throw "$Operation failed with exit code $LASTEXITCODE." }
}

function Read-JsonConfig([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    return Get-Content -Raw -LiteralPath $Path | ConvertFrom-Json
}

function Get-OpenCodeSettings {
    $settings = Read-JsonConfig (Join-Path $ProjectRoot 'src/KnowledgeAssistant.Api/appsettings.json')
    $development = Read-JsonConfig (Join-Path $ProjectRoot 'src/KnowledgeAssistant.Api/appsettings.Development.json')
    $settingsOpenCode = if ($settings -and $settings.PSObject.Properties['OpenCode']) { $settings.OpenCode } else { $null }
    $developmentOpenCode = if ($development -and $development.PSObject.Properties['OpenCode']) { $development.OpenCode } else { $null }
    $model = $OpenCodeModel
    if ([string]::IsNullOrWhiteSpace($model)) { $model = $env:OpenCode__Model }
    if ([string]::IsNullOrWhiteSpace($model) -and $developmentOpenCode) { $model = $developmentOpenCode.Model }
    if ([string]::IsNullOrWhiteSpace($model) -and $settingsOpenCode) { $model = $settingsOpenCode.Model }
    if ([string]::IsNullOrWhiteSpace($model)) {
        throw 'Set OpenCode:Model in appsettings or pass -OpenCodeModel. Choose a local/free model/provider to avoid API charges.'
    }

    $executable = $OpenCodeExecutable
    if ([string]::IsNullOrWhiteSpace($executable)) { $executable = $env:OPENCODE_CLI_PATH }
    if ([string]::IsNullOrWhiteSpace($executable) -and $developmentOpenCode) { $executable = $developmentOpenCode.Executable }
    if ([string]::IsNullOrWhiteSpace($executable) -and $settingsOpenCode) { $executable = $settingsOpenCode.Executable }

    $isDefault = [string]::IsNullOrWhiteSpace($executable) -or $executable -in @('opencode', 'opencode.exe')
    if ($isDefault -and $env:OPENCODE_CLI_PATH) { $executable = $env:OPENCODE_CLI_PATH; $isDefault = $false }
    if ($isDefault -and $env:APPDATA) {
        $npmRoot = Join-Path $env:APPDATA 'npm/node_modules'
        $candidates = @(
            (Join-Path $npmRoot '@opencode/cli/bin/opencode.exe'),
            (Join-Path $npmRoot 'opencode-ai/bin/opencode.exe'),
            (Join-Path $env:APPDATA 'npm/opencode.exe')
        )
        $executable = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    }
    if ([string]::IsNullOrWhiteSpace($executable)) {
        $command = Get-Command opencode.exe -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($command) { $executable = $command.Source }
        elseif ($env:OS -ne 'Windows_NT') { $executable = 'opencode' }
    }
    if ([string]::IsNullOrWhiteSpace($executable)) {
        throw 'OpenCode CLI was not found. Install it or set OPENCODE_CLI_PATH / -OpenCodeExecutable.'
    }

    return @{ Model = $model; Executable = $executable }
}

function Stop-ManagedProcesses {
    if (-not (Test-Path -LiteralPath $ProcessFile)) { return }
    $entries = @(Get-Content -Raw -LiteralPath $ProcessFile | ConvertFrom-Json)
    foreach ($entry in $entries) {
        $targetDll = [IO.Path]::GetFullPath([string]$entry.DllPath)
        $processId = [int]$entry.ProcessId
        $processInfo = Get-CimInstance Win32_Process -Filter "ProcessId = $processId" -ErrorAction SilentlyContinue
        if ($processInfo -and $processInfo.CommandLine -and $processInfo.CommandLine.IndexOf($targetDll, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
            Stop-Process -Id $processId -Force -ErrorAction SilentlyContinue
            Write-Host "Stopped $($entry.Name) (PID $processId)."
        }
    }
    Remove-Item -LiteralPath $ProcessFile -Force -ErrorAction SilentlyContinue
}

function Wait-Http([string]$Url, [string]$Name, [int]$TimeoutSeconds, [int]$ProcessId = 0, [string]$ErrorLog = '') {
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($ProcessId -gt 0 -and -not (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)) {
            if ($ErrorLog -and (Test-Path -LiteralPath $ErrorLog)) { Get-Content -Tail 30 -LiteralPath $ErrorLog }
            throw "$Name process exited before becoming ready."
        }
        try {
            $null = Invoke-RestMethod -Uri $Url -Method Get -TimeoutSec 4
            return
        }
        catch {
            Start-Sleep -Seconds 2
        }
    }
    throw "$Name did not become ready at $Url within $TimeoutSeconds seconds. See logs under data/run."
}

function Test-TcpPortOpen([int]$Port) {
    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $pending = $client.BeginConnect('127.0.0.1', $Port, $null, $null)
        if (-not $pending.AsyncWaitHandle.WaitOne(500)) { return $false }
        $client.EndConnect($pending)
        return $true
    }
    catch { return $false }
    finally { $client.Close() }
}

function Start-ManagedProcess([string]$Name, [string]$DllPath, [string]$WorkingDirectory) {
    $safeName = $Name.ToLowerInvariant()
    $stdoutPath = Join-Path $RunDirectory "$safeName.out.log"
    $stderrPath = Join-Path $RunDirectory "$safeName.err.log"
    $process = Start-Process -FilePath 'dotnet' -ArgumentList ('"' + $DllPath + '"') `
        -WorkingDirectory $WorkingDirectory -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath
    return [pscustomobject]@{
        Name = $Name
        ProcessId = $process.Id
        DllPath = [IO.Path]::GetFullPath($DllPath)
        StdoutPath = $stdoutPath
        StderrPath = $stderrPath
    }
}

if ($Stop) {
    Stop-ManagedProcesses
    if ($StopInfrastructure) {
        & docker compose -f $ComposeFile down
        Assert-NativeSuccess 'Stopping Docker Compose infrastructure'
    }
    return
}

if (Test-Path -LiteralPath $ProcessFile) {
    throw 'A managed API/worker launch is already recorded. Run .\run.ps1 -Stop first.'
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw '.NET 10 SDK is required.' }
if (-not $SkipInfrastructure) {
    if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { throw 'Docker Compose is required. Install Docker Desktop and start its Linux container engine.' }
    & docker info *> $null
    Assert-NativeSuccess 'Checking Docker engine'
    # Compose pulls missing images and starts every dependency, including this project's Qdrant.
    & docker compose -f $ComposeFile up -d
    Assert-NativeSuccess 'Starting infrastructure'

    $databaseReady = $false
    $deadline = [DateTime]::UtcNow.AddSeconds($ReadyTimeoutSeconds)
    while (-not $databaseReady -and [DateTime]::UtcNow -lt $deadline) {
        & docker compose -f $ComposeFile exec -T postgres pg_isready -U knowledge -d knowledge *> $null
        $databaseReady = $LASTEXITCODE -eq 0
        if (-not $databaseReady) { Start-Sleep -Seconds 2 }
    }
    if (-not $databaseReady) { throw 'PostgreSQL did not become ready. Check `docker compose logs postgres`.' }
    Wait-Http 'http://localhost:6333/readyz' 'Qdrant' $ReadyTimeoutSeconds
    Wait-Http 'http://localhost:7997/health' 'BGE embedding service' $ReadyTimeoutSeconds
}

$modelSettings = Get-OpenCodeSettings
if (-not $SkipBuild) {
    & dotnet build (Join-Path $ProjectRoot 'EnterpriseKnowledgeAssistant.sln') --configuration Release
    Assert-NativeSuccess 'Building EnterpriseKnowledgeAssistant'
}

if (-not $SkipMigration) {
    & dotnet ef --version *> $null
    if ($LASTEXITCODE -ne 0) {
        throw 'The EF CLI is missing. Install it with: dotnet tool install --global dotnet-ef --version 10.0.4'
    }
    & dotnet ef database update --project (Join-Path $ProjectRoot 'src/KnowledgeAssistant.Infrastructure') `
        --startup-project (Join-Path $ProjectRoot 'src/KnowledgeAssistant.Infrastructure')
    Assert-NativeSuccess 'Applying database migrations'
}

New-Item -ItemType Directory -Force -Path $RunDirectory | Out-Null
$apiDll = Join-Path $ProjectRoot 'src/KnowledgeAssistant.Api/bin/Release/net10.0/KnowledgeAssistant.Api.dll'
$workerDll = Join-Path $ProjectRoot 'src/KnowledgeAssistant.Worker/bin/Release/net10.0/KnowledgeAssistant.Worker.dll'
if (-not (Test-Path -LiteralPath $apiDll) -or -not (Test-Path -LiteralPath $workerDll)) {
    throw 'Release assemblies are missing. Run without -SkipBuild.'
}
foreach ($port in @(5224, 5225)) {
    if (Test-TcpPortOpen $port) { throw "Port $port is already in use. Stop the existing service before launching this workspace." }
}

$oldModel = $env:OpenCode__Model
$oldExecutable = $env:OpenCode__Executable
$oldApiUrls = $env:ASPNETCORE_URLS
$oldAspNetEnvironment = $env:ASPNETCORE_ENVIRONMENT
$oldDotNetEnvironment = $env:DOTNET_ENVIRONMENT
$oldAutoMigrate = $env:Database__AutoMigrate
$started = @()
try {
    $env:OpenCode__Model = $modelSettings.Model
    $env:OpenCode__Executable = $modelSettings.Executable
    $env:ASPNETCORE_ENVIRONMENT = 'Development'
    $env:DOTNET_ENVIRONMENT = 'Development'
    $env:Database__AutoMigrate = 'false'
    $env:ASPNETCORE_URLS = $ApiUrl
    $started += Start-ManagedProcess 'API' $apiDll (Split-Path -Parent $apiDll)
    Remove-Item Env:ASPNETCORE_URLS -ErrorAction SilentlyContinue
    $started += Start-ManagedProcess 'Worker' $workerDll (Split-Path -Parent $workerDll)
}
catch {
    foreach ($entry in $started) { Stop-Process -Id $entry.ProcessId -Force -ErrorAction SilentlyContinue }
    throw
}
finally {
    if ($null -eq $oldModel) { Remove-Item Env:OpenCode__Model -ErrorAction SilentlyContinue } else { $env:OpenCode__Model = $oldModel }
    if ($null -eq $oldExecutable) { Remove-Item Env:OpenCode__Executable -ErrorAction SilentlyContinue } else { $env:OpenCode__Executable = $oldExecutable }
    if ($null -eq $oldApiUrls) { Remove-Item Env:ASPNETCORE_URLS -ErrorAction SilentlyContinue } else { $env:ASPNETCORE_URLS = $oldApiUrls }
    if ($null -eq $oldAspNetEnvironment) { Remove-Item Env:ASPNETCORE_ENVIRONMENT -ErrorAction SilentlyContinue } else { $env:ASPNETCORE_ENVIRONMENT = $oldAspNetEnvironment }
    if ($null -eq $oldDotNetEnvironment) { Remove-Item Env:DOTNET_ENVIRONMENT -ErrorAction SilentlyContinue } else { $env:DOTNET_ENVIRONMENT = $oldDotNetEnvironment }
    if ($null -eq $oldAutoMigrate) { Remove-Item Env:Database__AutoMigrate -ErrorAction SilentlyContinue } else { $env:Database__AutoMigrate = $oldAutoMigrate }
}

$started | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $ProcessFile -Encoding UTF8
try {
    Wait-Http "$ApiUrl/health/ready" 'API' $ReadyTimeoutSeconds $started[0].ProcessId $started[0].StderrPath
    Wait-Http "$WorkerUrl/health/ready" 'Worker' $ReadyTimeoutSeconds $started[1].ProcessId $started[1].StderrPath
}
catch {
    Stop-ManagedProcesses
    throw
}

Write-Host ''
Write-Host 'Aegis Knowledge is ready.' -ForegroundColor Green
Write-Host "API:    $ApiUrl"
Write-Host "Worker: $WorkerUrl"
Write-Host "Logs:   $RunDirectory"
Write-Host 'Stop API and worker with: .\run.ps1 -Stop'
Write-Host 'Stop them and Docker dependencies with: .\run.ps1 -Stop -StopInfrastructure'
