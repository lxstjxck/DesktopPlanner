param([string]$CompilerPath)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
if (!$CompilerPath) {
    $portable = Join-Path $root '.data/tools/inno-6.7.3/ISCC.exe'
    $installed = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6/ISCC.exe'
    if (Test-Path -LiteralPath $portable) { $CompilerPath = $portable }
    else { $CompilerPath = $installed }
}
if (!(Test-Path -LiteralPath $CompilerPath -PathType Leaf)) { throw 'Inno Setup compiler not found.' }
$runner = Join-Path $root 'tests/DesktopPlanner.Update.Tests/bin/Debug/net10.0-windows/DesktopPlanner.Update.Tests.exe'
if (!(Test-Path -LiteralPath $runner -PathType Leaf)) { throw 'Build the solution in Debug before running the fixture.' }

$id = [guid]::NewGuid().ToString('N')
$sandbox = Join-Path $root ".data/update-fixture-$id"
$target = Join-Path $sandbox 'Installed fixture'
$data = Join-Path $sandbox 'Synthetic data'
New-Item -ItemType Directory -Path $target, $data | Out-Null
$payload = Join-Path $sandbox 'payload.txt'
$installedFile = Join-Path $target 'planner.txt'
$database = Join-Path $data 'planner.db'
$backup = Join-Path $data 'planner.backup'
$iss = Join-Path $sandbox 'fixture.iss'
[IO.File]::WriteAllText($database, 'synthetic data')
[IO.File]::WriteAllText($backup, 'synthetic backup')
@"
[Setup]
AppId=DesktopPlanner-UpdateFixture-$id
AppName=DesktopPlanner update fixture
AppVersion={#FixtureVersion}
DefaultDirName=$target
OutputDir=$sandbox
OutputBaseFilename=update-fixture-{#FixtureVersion}
PrivilegesRequired=lowest
Uninstallable=no
SetupMutex=Local\DesktopPlanner.UpdateFixture.$id
CloseApplications=no
RestartApplications=no
[Files]
Source: "$payload"; DestDir: "{app}"; DestName: "planner.txt"; Flags: ignoreversion
[Code]
function InitializeSetup(): Boolean;
begin
  Result := ExpandConstant('{param:FIXTUREFAIL|0}') <> '1';
end;
"@ | Set-Content -LiteralPath $iss -Encoding UTF8

foreach ($version in '1.0.2', '1.1.0') {
    [IO.File]::WriteAllText($payload, $version)
    & $CompilerPath /Q "/DFixtureVersion=$version" $iss
    if ($LASTEXITCODE -ne 0) { throw 'Fixture compilation failed.' }
}

function Invoke-Fixture([string]$Version, [string]$Scenario, [switch]$Fail) {
    $setup = Join-Path $sandbox "update-fixture-$Version.exe"
    $log = Join-Path $sandbox "$Scenario.log"
    & $runner inno $setup /SP- /SILENT /NORESTART /SUPPRESSMSGBOXES /DESKTOPPLANNERUPDATE=1 "/DIR=$target" "/LOG=$log" "/FIXTUREFAIL=$([int]$Fail.IsPresent)"
    if (($LASTEXITCODE -ne 0) -ne $Fail.IsPresent -or !(Test-Path -LiteralPath $log -PathType Leaf)) {
        throw "Unexpected result for fixture scenario $Scenario (exit $LASTEXITCODE)."
    }
}

Invoke-Fixture '1.0.2' 'baseline'
Invoke-Fixture '1.1.0' 'failed' -Fail
if ([IO.File]::ReadAllText($installedFile) -ne '1.0.2') { throw 'Failed setup changed the previous fixture version.' }
Invoke-Fixture '1.1.0' 'retry'
if ([IO.File]::ReadAllText($installedFile) -ne '1.1.0' -or
    [IO.File]::ReadAllText($database) -ne 'synthetic data' -or
    [IO.File]::ReadAllText($backup) -ne 'synthetic backup') { throw 'Fixture upgrade verification failed.' }
Write-Host 'PASS: isolated Inno Setup baseline, failure, retry and data preservation.'
