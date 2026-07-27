param(
    [Parameter(Mandatory = $true)]
    [string]$ExecutablePath,
    [switch]$DoNotStart
)

$ErrorActionPreference = "Stop"
$resolved = (Resolve-Path -LiteralPath $ExecutablePath).Path
$taskName = "Astronomy Cloud Sync"
$stateDirectory = Join-Path ([Environment]::GetFolderPath("LocalApplicationData")) "AstronomyCloud\Sync"
$configurationPath = Join-Path $stateDirectory "configuration.json"
$pairingMarkerPath = Join-Path $stateDirectory "paired"
$userId = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name

if (-not (Test-Path $configurationPath) -or -not (Test-Path $pairingMarkerPath)) {
    throw "Configure and connect Astronomy Cloud Sync as this user before enabling background sync."
}

$action = New-ScheduledTaskAction -Execute $resolved -Argument "service"
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $userId
$principal = New-ScheduledTaskPrincipal `
    -UserId $userId `
    -LogonType Interactive `
    -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet `
    -StartWhenAvailable `
    -MultipleInstances IgnoreNew `
    -RestartCount 3 `
    -RestartInterval (New-TimeSpan -Minutes 1) `
    -ExecutionTimeLimit (New-TimeSpan -Seconds 0)

Register-ScheduledTask `
    -TaskName $taskName `
    -Action $action `
    -Trigger $trigger `
    -Principal $principal `
    -Settings $settings `
    -Force | Out-Null
Enable-ScheduledTask -TaskName $taskName | Out-Null
if (-not $DoNotStart) {
    Start-ScheduledTask -TaskName $taskName
}
