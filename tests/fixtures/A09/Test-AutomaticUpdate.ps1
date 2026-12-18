$ErrorActionPreference = 'Stop'
if (!(Test-Path -LiteralPath (Join-Path $PSScriptRoot 'isolated-windows'))) {
    throw 'Run this kit in disposable Windows and create the isolated-windows marker there.'
}
$app = Join-Path $env:LOCALAPPDATA 'Programs/DesktopPlanner-A09/DesktopPlanner.App.exe'
$initial = Join-Path $PSScriptRoot 'DesktopPlanner-Setup-1.0.2-win-x64.exe'

function Wait-For([scriptblock]$Condition, [string]$Failure) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $errors = Join-Path $env:DESKTOPPLANNER_A09_FIXTURE 'a09-errors'
        if (Test-Path -LiteralPath $errors) { throw (Get-Content -LiteralPath $errors -Raw) }
        if (& $Condition) { return }
        Start-Sleep -Milliseconds 200
    } while ($timer.Elapsed.TotalSeconds -lt 50)
    throw $Failure
}

function File-Has([string]$Name, [string]$Pattern) {
    $path = Join-Path $env:DESKTOPPLANNER_A09_FIXTURE $Name
    (Test-Path -LiteralPath $path) -and [bool](Select-String -LiteralPath $path -Pattern $Pattern -Quiet)
}

function Count-Lines([string]$Name) {
    $path = Join-Path $env:DESKTOPPLANNER_A09_FIXTURE $Name
    if (Test-Path -LiteralPath $path) { return @(Get-Content -LiteralPath $path).Count }
    return 0
}

function Set-Marker([string]$Name) { New-Item -ItemType File -Path (Join-Path $env:DESKTOPPLANNER_A09_FIXTURE $Name) -Force | Out-Null }
function Clear-Marker([string]$Name) { Remove-Item -LiteralPath (Join-Path $env:DESKTOPPLANNER_A09_FIXTURE $Name) }
function Log-Has([string]$Pattern) {
    $logs = Get-ChildItem -LiteralPath (Join-Path $env:DESKTOPPLANNER_DATA_DIR 'logs') -File -ErrorAction SilentlyContinue
    [bool]($logs | Select-String -Pattern $Pattern -Quiet)
}

function Send-Command([string]$Command, [string]$Expected) {
    $results = Count-Lines 'a09-results'
    $path = Join-Path $env:DESKTOPPLANNER_A09_FIXTURE 'a09-command'
    [IO.File]::WriteAllText("$path.tmp", $Command)
    Move-Item -LiteralPath "$path.tmp" -Destination $path
    if (!$Expected) { return }
    Wait-For { (Count-Lines 'a09-results') -gt $results -and (File-Has 'a09-results' $Expected) } "Fixture command did not complete: $Command."
}

function Start-Scenario([string]$Name) {
    $fixture = Join-Path $PSScriptRoot $Name
    New-Item -ItemType Directory -Path $fixture | Out-Null
    Get-ChildItem -LiteralPath $PSScriptRoot -File | Where-Object Name -Match '^DesktopPlanner-Setup-|^release\.json$' | Copy-Item -Destination $fixture
    $env:DESKTOPPLANNER_A09_FIXTURE = $fixture
    $env:DESKTOPPLANNER_DATA_DIR = Join-Path $fixture 'data'
    Set-Marker 'isolated-windows'
    Set-Marker 'a09-auto'
    $setup = Start-Process -FilePath $initial -ArgumentList '/SP-','/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -WindowStyle Hidden -Wait -PassThru
    if ($setup.ExitCode -ne 0) { throw "Initial setup exited with $($setup.ExitCode)." }
    $process = Start-Process -FilePath $app -WindowStyle Hidden -PassThru
    Wait-For { File-Has 'a09-started' "^$($process.Id) 1\.0\.2 enabled=False$" } 'App did not start with the setting disabled.'
    $process
}

$original = Start-Scenario 'automatic-recovery'
Send-Command 'seed' '^seed enabled=False$'
if ((Count-Lines 'a09-checks') -ne 0) { throw 'Opt-out should not check for releases.' }
Send-Command 'toggle' '^toggle enabled=True$'
Wait-For { File-Has 'a09-verified' "^$($original.Id)$" } 'No verified staged installer.'
Start-Sleep -Seconds 2
if ($original.HasExited -or (Count-Lines 'a09-attempts') -ne 0) { throw 'Installation started while the user was active.' }
Send-Command 'toggle' '^toggle enabled=False$'
Set-Marker 'a09-idle'
Start-Sleep -Seconds 3
if ($original.HasExited -or (Count-Lines 'a09-attempts') -ne 0 -or (Count-Lines 'a09-checks') -ne 1) {
    throw 'Opt-out did not cancel the pending installation.'
}
Clear-Marker 'a09-idle'
Send-Command 'fail-save' '^fail-save enabled=False$'
Send-Command 'toggle' '^toggle enabled=True$'
Wait-For { (Count-Lines 'a09-verified') -ge 2 } 'No second verified installer.'
Set-Marker 'a09-idle'
Wait-For { Log-Has 'Automatic update failed' } 'Save failure did not veto the automatic update.'
Clear-Marker 'a09-idle'
if ($original.HasExited -or (Count-Lines 'a09-attempts') -ne 0) { throw 'Setup started despite the save failure.' }
Send-Command 'repair-save' '^repair-save enabled=True$'
Set-Marker 'a09-fail'
Set-Marker 'a09-idle'
Wait-For { (Count-Lines 'a09-started') -eq 2 -and (Log-Has 'restarted after an automatic installation failure') } 'A failed setup did not restart DesktopPlanner.'
Send-Command 'verify' '^verify enabled=True$'
Start-Sleep -Seconds 6
if ((Count-Lines 'a09-attempts') -ne 1 -or !(File-Has 'a09-attempts' '/VERYSILENT .*?/NORESTART')) {
    throw 'Failed version was retried or setup flags were incorrect.'
}
Send-Command 'exit'
Wait-For { !(Get-Process DesktopPlanner.App -ErrorAction SilentlyContinue | Where-Object Path -eq $app) } 'Fixture app did not exit.'
Write-Output 'PASS: default off, active user deferral, opt-out, failed save veto, installer failure recovery and one attempt per version.'

$original = Start-Scenario 'automatic-success'
Send-Command 'seed' '^seed enabled=False$'
Send-Command 'toggle' '^toggle enabled=True$'
Wait-For { File-Has 'a09-verified' "^$($original.Id)$" } 'No verified installer for the success scenario.'
Set-Marker 'a09-idle'
Wait-For { File-Has 'a09-started' '^\d+ 1\.0\.3 enabled=True$' } 'Successful setup did not restart into version 1.0.3.'
Send-Command 'verify' '^verify enabled=True$'
$logs = Get-ChildItem -LiteralPath (Join-Path $env:DESKTOPPLANNER_DATA_DIR 'logs') -File
if (@($logs | Select-String -Pattern 'Automatic update installed successfully').Count -ne 1 -or
    (Count-Lines 'a09-attempts') -ne 1 -or !(File-Has 'a09-attempts' '/VERYSILENT .*?/NORESTART') -or
    !$original.HasExited) { throw 'Update notification, setup flags or process exit did not match expectations.' }
Send-Command 'exit'
Wait-For { !(Get-Process DesktopPlanner.App -ErrorAction SilentlyContinue | Where-Object Path -eq $app) } 'Updated fixture app did not exit.'
Write-Output 'PASS: verified Inno upgrade, silent/no reboot, restart into 1.0.3, persisted data and opt-in, one success notification.'
