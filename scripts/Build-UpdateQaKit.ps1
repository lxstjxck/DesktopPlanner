param(
    [string]$CompilerPath,
    [string]$OutputDirectory,
    [string]$SourceRef = 'HEAD'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$fixtures = Join-Path $root 'tests/fixtures/A09'
if (!$CompilerPath) {
    $portable = Join-Path $root '.data/tools/inno-6.7.3/ISCC.exe'
    if (Test-Path -LiteralPath $portable -PathType Leaf) { $CompilerPath = $portable }
    else { $CompilerPath = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6/ISCC.exe' }
}
if (!(Test-Path -LiteralPath $CompilerPath -PathType Leaf)) { throw 'Set -CompilerPath to an existing Inno Setup compiler.' }
$CompilerPath = (Resolve-Path -LiteralPath $CompilerPath).Path
if (!$OutputDirectory) {
    $OutputDirectory = Join-Path $root ('.data/a09-' + [guid]::NewGuid().ToString('N'))
}
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Use a new A09 output directory.' }
$work = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$source = Join-Path $work 'source'
$kit = (New-Item -ItemType Directory -Path (Join-Path $work 'kit')).FullName
$archive = Join-Path $work 'source.zip'
& git -C $root archive --format=zip "--output=$archive" $SourceRef -- src installer scripts/Build-Installer.ps1 Directory.Build.props global.json NuGet.Config
if ($LASTEXITCODE -ne 0) { throw 'Could not archive A09 source.' }
Expand-Archive -LiteralPath $archive -DestinationPath $source

# Only this disposable source tree gets the local HTTP handler and Inno hooks.
function Set-FixtureSource([string]$RelativePath, [string]$Old, [string]$New) {
    $path = Join-Path $source $RelativePath
    $content = [IO.File]::ReadAllText($path)
    if (!$content.Contains($Old)) { throw "Missing fixture insertion point in $RelativePath." }
    [IO.File]::WriteAllText($path, $content.Replace($Old, $New))
}

$infra = 'src/DesktopPlanner.Infrastructure'
Copy-Item -LiteralPath (Join-Path $fixtures 'A09ReleaseSource.cs') -Destination (Join-Path $source $infra)
Set-FixtureSource "$infra/GitHubUpdates.cs" 'public GitHubUpdates() : this(SharedClient)' 'public GitHubUpdates() : this(A09ReleaseSource.CreateClient())'
$originalId = '22D96EC1-E9A3-4B38-A60E-FB562BC5DF38'
$fixtureId = 'C62581B9-B5F7-4B20-BC75-92A349DAA94D'
$iss = 'installer/DesktopPlanner.iss'
Set-FixtureSource $iss $originalId $fixtureId
Set-FixtureSource 'src/DesktopPlanner.App/UpdateHandoff.cs' $originalId $fixtureId
Set-FixtureSource $iss 'AppName=DesktopPlanner' 'AppName=DesktopPlanner A09 QA'
Set-FixtureSource $iss 'Programs\DesktopPlanner' 'Programs\DesktopPlanner-A09'
Set-FixtureSource $iss '{userprograms}\DesktopPlanner' '{userprograms}\DesktopPlanner A09 QA'
Set-FixtureSource $iss '{userdesktop}\DesktopPlanner' '{userdesktop}\DesktopPlanner A09 QA'
Set-FixtureSource $iss 'ValueName: "DesktopPlanner"' 'ValueName: "DesktopPlanner A09 QA"'
Set-FixtureSource $iss "RunKey, 'DesktopPlanner'" "RunKey, 'DesktopPlanner A09 QA'"
$issPath = Join-Path $source $iss
[IO.File]::AppendAllText($issPath, "`r`n" + [IO.File]::ReadAllText((Join-Path $fixtures 'SetupEvents.iss')))

$startup = @'
        base.OnStartup(e);
        var a09Root = Environment.GetEnvironmentVariable("DESKTOPPLANNER_A09_FIXTURE");
        if (string.IsNullOrEmpty(a09Root) || !File.Exists(Path.Combine(a09Root, "isolated-windows"))
            || !string.Equals(Environment.GetEnvironmentVariable("DESKTOPPLANNER_DATA_DIR"),
                Path.Combine(a09Root, "data"), StringComparison.OrdinalIgnoreCase))
        {
            Shutdown(90);
            return;
        }
        if (e.Args.FirstOrDefault() == UpdateHandoff.CleanupMode
            && File.Exists(Path.Combine(a09Root, "a09-fail-restart")))
        {
            Shutdown(91);
            return;
        }
'@
Set-FixtureSource 'src/DesktopPlanner.App/App.xaml.cs' '        base.OnStartup(e);' $startup

$app = 'src/DesktopPlanner.App'
Copy-Item -LiteralPath (Join-Path $fixtures 'AutomaticUpdateHarness.cs') -Destination (Join-Path $source $app)
Set-FixtureSource "$app/App.AutomaticUpdates.cs" 'ex => Log.Warning(ex, "Automatic update failed"));' 'ex => Log.Warning(ex, "Automatic update failed"), A09WaitAsync);'
Set-FixtureSource "$app/App.AutomaticUpdates.cs" 'WindowsUpdateSafety.IsIdleFor(AutomaticUpdateIdle)' 'A09IsIdle()'
Set-FixtureSource "$app/App.AutomaticUpdates.cs" 'try { automaticUpdates.SetEnabled(await automaticUpdateSettings.IsEnabledAsync()); }' 'try { automaticUpdates.SetEnabled(await automaticUpdateSettings.IsEnabledAsync()); StartA09Driver(); }'
Set-FixtureSource "$app/App.AutomaticUpdates.cs" 'var lastAttempt = await automaticUpdateSettings.LastAttemptAsync();' 'var lastAttempt = await automaticUpdateSettings.LastAttemptAsync(); A09Write("a09-checks", Environment.ProcessId + "\n");'
Set-FixtureSource "$app/App.AutomaticUpdates.cs" 'return staged;' 'A09Write("a09-verified", Environment.ProcessId + "\n"); return staged;'
Copy-Item -LiteralPath (Join-Path $fixtures 'Test-AutomaticUpdate.ps1') -Destination $kit

foreach ($version in '1.0.2', '1.0.3') {
    & (Join-Path $source 'scripts/Build-Installer.ps1') -Version $version -CompilerPath $CompilerPath
    $name = "DesktopPlanner-Setup-$version-win-x64.exe"
    foreach ($asset in $name, "$name.sha256") {
        Copy-Item -LiteralPath (Join-Path $source "artifacts/installer/$asset") -Destination $kit
    }
    $expected = (Get-Content -LiteralPath (Join-Path $kit "$name.sha256") -Raw).Trim()
    $hash = (Get-FileHash -LiteralPath (Join-Path $kit $name) -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($expected -cne "$hash  $name") { throw "Incorrect package hash for $version." }
}
$target = 'DesktopPlanner-Setup-1.0.3-win-x64.exe'
$assets = foreach ($asset in $target, "$target.sha256") {
    $path = Join-Path $kit $asset
    @{
        name = $asset
        state = 'uploaded'
        size = (Get-Item -LiteralPath $path).Length
        digest = 'sha256:' + (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
        browser_download_url = "https://github.com/lxstjxck/DesktopPlanner/releases/download/v1.0.3/$asset"
    }
}
$metadata = @{ tag_name = 'v1.0.3'; draft = $false; prerelease = $false; body = 'Local A09 fixture'; assets = @($assets) }
[IO.File]::WriteAllText((Join-Path $kit 'release.json'), ($metadata | ConvertTo-Json -Depth 4))

$verify = (New-Item -ItemType Directory -Path (Join-Path $source 'verify')).FullName
@'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0-windows</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../src/DesktopPlanner.Infrastructure/DesktopPlanner.Infrastructure.csproj" />
  </ItemGroup>
</Project>
'@ | Set-Content -LiteralPath (Join-Path $verify 'Verify.csproj') -Encoding UTF8
Copy-Item -LiteralPath (Join-Path $fixtures 'Verify.cs') -Destination $verify
$previousFixture = $env:DESKTOPPLANNER_A09_FIXTURE
$env:DESKTOPPLANNER_A09_FIXTURE = $kit
Push-Location $source
try {
    dotnet run --project (Join-Path $verify 'Verify.csproj') --configuration Release
    if ($LASTEXITCODE -ne 0) { throw 'Local A09 metadata or package verification failed.' }
}
finally {
    Pop-Location
    $env:DESKTOPPLANNER_A09_FIXTURE = $previousFixture
}
Write-Host "A09 kit (copy only this directory to isolated Windows): $kit"
