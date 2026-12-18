param([switch]$Fullscreen, [switch]$DesktopInput, [switch]$SkipUpdateDialog, [string]$ExecutablePath)
$ErrorActionPreference = 'Stop'
$executable = if ($ExecutablePath) { (Resolve-Path -LiteralPath $ExecutablePath).Path }
$projectRoot = Split-Path $PSScriptRoot -Parent
Push-Location $projectRoot
$previousDataDirectory = $env:DESKTOPPLANNER_DATA_DIR
try {
    $smokeBuild = Join-Path $projectRoot '.data/smoke-build'
    if (!$executable) {
        dotnet build src/DesktopPlanner.App --no-restore --output $smokeBuild
        if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
        $executable = Join-Path $smokeBuild 'DesktopPlanner.App.exe'
    }
    $env:DESKTOPPLANNER_DATA_DIR = Join-Path $projectRoot ('.data/smoke-' + [Guid]::NewGuid().ToString('N'))
    $arguments = if ($Fullscreen) { @('--smoke-test', '--fullscreen-smoke') } else { @('--smoke-test') }
    if ($DesktopInput) { $arguments += '--desktop-input-smoke' }
    if ($SkipUpdateDialog) { $arguments += '--skip-update-dialog' }
    $process = Start-Process -FilePath $executable -ArgumentList $arguments -WindowStyle Hidden -PassThru
    if (-not $process.WaitForExit(30000)) { throw "Smoke test timed out; inspect process $($process.Id) and logs in $env:DESKTOPPLANNER_DATA_DIR" }
    if ($process.ExitCode -ne 0) { throw "Smoke test exit code: $($process.ExitCode)" }
    $reopened = Start-Process -FilePath $executable -ArgumentList @('--smoke-test', '--verify-note-pages-reopen') -WindowStyle Hidden -PassThru
    if (-not $reopened.WaitForExit(30000)) { throw "Notes reopen smoke timed out; inspect process $($reopened.Id)" }
    if ($reopened.ExitCode -ne 0) { throw "Notes reopen smoke exit code: $($reopened.ExitCode)" }
    foreach ($name in @('Todo', 'MonthTracker', 'Week', 'Completed', 'Inbox', 'Notes')) {
        if (-not (Test-Path -LiteralPath (Join-Path $env:DESKTOPPLANNER_DATA_DIR "$name.png"))) { throw "Missing image: $name" }
    }
    $textLogs = @(Get-ChildItem -LiteralPath (Join-Path $env:DESKTOPPLANNER_DATA_DIR 'logs') -Filter '*.txt')
    if ($textLogs.Count -eq 0) { throw 'Missing text logs' }
    $logText = Get-Content -LiteralPath $textLogs[0].FullName -Raw
    if ($logText -notmatch 'Data reset cancelled' -or $logText -notmatch 'All widget data and undo history cleared') { throw 'Missing reset diagnostics' }
    if ($logText -notmatch 'Note page probe passed' -or $logText -notmatch 'Note pages and selection survived process restart') { throw 'Missing note page diagnostics' }
    if ($logText -notmatch 'Session-ending probe passed') { throw 'Missing session-ending diagnostics' }
    if (!$SkipUpdateDialog -and $logText -notmatch 'Dialog contrast probe passed') { throw 'Missing dialog contrast diagnostics' }
    if ($Fullscreen -and $logText -notmatch 'Display layout probe passed') { throw 'Missing display layout diagnostics' }
    if ($Fullscreen -and $logText -notmatch 'Desktop host recovery probe passed') { throw 'Missing desktop host recovery diagnostics' }
    Write-Output "Smoke passed. Database, logs and window images: $env:DESKTOPPLANNER_DATA_DIR"
}
finally {
    $env:DESKTOPPLANNER_DATA_DIR = $previousDataDirectory
    Pop-Location
}

