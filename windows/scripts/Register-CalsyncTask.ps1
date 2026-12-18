<#
.SYNOPSIS
Sets up a scheduled task that syncs your calendars once every few minutes.

.DESCRIPTION
Registers a Task Scheduler task that runs "Calsync.exe -Once" as you, every
-Minutes minutes. By default it runs whether or not you're logged on, which
needs your Windows password: Task Scheduler stores it so the task can log on
as you and decrypt your Calsync sign-ins. Run it again after you change your
password.

Sign in to both calendars in the Calsync tray app first. The tray app and the
task can both run; they take turns.

.PARAMETER Path
Calsync.exe. Defaults to the one next to this script.

.PARAMETER Minutes
How often to sync. Defaults to 15.

.PARAMETER TaskName
The task's name in Task Scheduler. Defaults to Calsync.

.PARAMETER OnlyWhenLoggedOn
Run only while you're logged on, without storing your password. Use this if
you sign in to Windows with only a PIN, or if policy blocks stored passwords.

.PARAMETER Unregister
Remove the task instead.

.EXAMPLE
.\Register-CalsyncTask.ps1 -Minutes 10

.EXAMPLE
.\Register-CalsyncTask.ps1 -Unregister
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$Path = (Join-Path $PSScriptRoot 'Calsync.exe'),
    [ValidateRange(1, 1440)]
    [int]$Minutes = 15,
    [string]$TaskName = 'Calsync',
    [switch]$OnlyWhenLoggedOn,
    [switch]$Unregister
)

$ErrorActionPreference = 'Stop'

if ($Unregister) {
    if ($PSCmdlet.ShouldProcess($TaskName, 'Unregister scheduled task')) {
        Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
        Write-Host "Removed the $TaskName task."
    }
    return
}

if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
    throw "Can't find Calsync.exe at $Path. Pass its location with -Path."
}
$exe = (Resolve-Path -LiteralPath $Path).ProviderPath
$user = [Security.Principal.WindowsIdentity]::GetCurrent().Name

$action = New-ScheduledTaskAction -Execute $exe -Argument '-Once' -WorkingDirectory (Split-Path $exe)
# No -RepetitionDuration: repeats indefinitely.
$trigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) `
    -RepetitionInterval (New-TimeSpan -Minutes $Minutes)
$settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -StartWhenAvailable `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit (New-TimeSpan -Minutes 10)
$task = @{
    TaskName    = $TaskName
    Description = "Syncs Google and Outlook calendars every $Minutes minutes. Exit codes: 0 ok, 1 failed, 3 sign-in needed, 4 not set up, 5 network trouble."
    Action      = $action
    Trigger     = $trigger
    Settings    = $settings
    Force       = $true
}

if (-not $PSCmdlet.ShouldProcess("$TaskName (every $Minutes minutes as $user)", 'Register scheduled task')) {
    return
}

if ($OnlyWhenLoggedOn) {
    $principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
    Register-ScheduledTask @task -Principal $principal | Out-Null
} else {
    $credential = Get-Credential -UserName $user `
        -Message "Your Windows password, so the task can run while you're logged off"
    if (-not $credential) { throw 'Cancelled.' }
    Register-ScheduledTask @task -User $user -Password $credential.GetNetworkCredential().Password `
        -RunLevel Limited | Out-Null
}

Write-Host "Registered the $TaskName task: Calsync.exe -Once every $Minutes minutes, as $user."
Write-Host "Run it now:      Start-ScheduledTask -TaskName $TaskName"
Write-Host "Check the last:  (Get-ScheduledTaskInfo -TaskName $TaskName).LastTaskResult"
