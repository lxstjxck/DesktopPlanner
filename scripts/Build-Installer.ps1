param(
    [string]$Version,
    [string]$CompilerPath,
    [switch]$SkipPublish,
    [string]$SigningThumbprint,
    [string]$SignToolPath,
    [string]$TimestampUrl
)
$ErrorActionPreference = 'Stop'
if ($SigningThumbprint) {
    if ($SigningThumbprint -notmatch '\A[0-9a-f]{40}\z' -or
        $TimestampUrl -notmatch '\Ahttps?://[^\s]+\z') {
        throw 'Signing requires a certificate thumbprint from CurrentUser\My and an RFC 3161 timestamp URL.'
    }
    if (!$SignToolPath) {
        $signTool = Get-Command signtool.exe -ErrorAction SilentlyContinue
        if ($signTool) { $SignToolPath = $signTool.Source }
    }
    if (!$SignToolPath -or !(Test-Path -LiteralPath $SignToolPath -PathType Leaf)) {
        throw 'SignTool not found. Set -SignToolPath to the Windows SDK signtool.exe.'
    }
    $SignToolPath = (Resolve-Path -LiteralPath $SignToolPath).Path
} elseif ($SignToolPath -or $TimestampUrl) {
    throw 'Set -SigningThumbprint to enable signing.'
}
function Sign-ReleaseFile([string]$File) {
    & $SignToolPath sign /sha1 $SigningThumbprint /fd SHA256 /tr $TimestampUrl /td SHA256 $File
    if ($LASTEXITCODE -ne 0) { throw 'SignTool signing failed or reported a warning.' }
    & $SignToolPath verify /pa /all /tw $File
    if ($LASTEXITCODE -ne 0) { throw 'SignTool verification failed or reported a warning.' }
}
$root = Split-Path $PSScriptRoot -Parent
$propsPath = Join-Path $root 'Directory.Build.props'
if (!(Test-Path -LiteralPath $propsPath)) { throw "Version source not found: $propsPath" }
if (!$Version) {
    [xml]$props = Get-Content -LiteralPath $propsPath -Raw
    $Version = [string]($props.Project.PropertyGroup.DesktopPlannerVersion | Select-Object -First 1).InnerText
}
if ($Version -cnotmatch '\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z' -or
    @($Version.Split('.') | Where-Object { [double]$_ -gt 65535 }).Count -ne 0) {
    throw "Invalid DesktopPlanner version '$Version'. Expected major.minor.patch with components between 0 and 65535."
}
$publish = Join-Path $root 'artifacts/publish/win-x64'
if (!$CompilerPath) {
    $portable = Join-Path $root '.data/tools/inno-6.7.3/ISCC.exe'
    $installed = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6/ISCC.exe'
    if (Test-Path -LiteralPath $portable) { $CompilerPath = $portable }
    elseif (Test-Path -LiteralPath $installed) { $CompilerPath = $installed }
    else {
        & (Join-Path $PSScriptRoot 'Get-InstallerCompiler.ps1')
        $CompilerPath = $portable
    }
}
if (!(Test-Path -LiteralPath $CompilerPath)) { throw "Inno Setup compiler not found: $CompilerPath" }
if (!$SkipPublish) {
    # Publish to a fresh directory to prevent stale binaries entering an update.
    $stage = Join-Path $root ('artifacts/publish/build-' + [guid]::NewGuid().ToString('N'))
    & dotnet publish (Join-Path $root 'src/DesktopPlanner.App') -c Release -r win-x64 --self-contained true '-p:PublishSingleFile=true' '-p:IncludeNativeLibrariesForSelfExtract=true' '-p:PublishTrimmed=false' "-p:DesktopPlannerVersion=$Version" '-p:DebugType=None' '-p:DebugSymbols=false' -o $stage
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
    $publish = $stage
}
$executable = Join-Path $publish 'DesktopPlanner.App.exe'
if (!(Test-Path -LiteralPath $executable -PathType Leaf)) { throw "Single-file executable not found: $executable" }
$info = [Diagnostics.FileVersionInfo]::GetVersionInfo($executable)
$binaryVersion = "$($info.FileMajorPart).$($info.FileMinorPart).$($info.FileBuildPart)"
if ($binaryVersion -ne $Version -or $info.FilePrivatePart -ne 0) {
    throw "Executable version $($info.FileVersion) does not match package version $Version."
}
$extraFiles = @(Get-ChildItem -LiteralPath $publish -Force | Where-Object Name -ne 'DesktopPlanner.App.exe')
if ($extraFiles.Count -ne 0) { throw "Single-file publish contains extra files: $($extraFiles.Name -join ', ')" }
if ($SigningThumbprint) {
    if ($SkipPublish) {
        $publish = Join-Path $root ('artifacts/publish/sign-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $publish | Out-Null
        Copy-Item -LiteralPath $executable -Destination $publish
        $executable = Join-Path $publish 'DesktopPlanner.App.exe'
    }
    Sign-ReleaseFile $executable
}
$setup = Join-Path $root "artifacts/installer/DesktopPlanner-Setup-$Version-win-x64.exe"
$checksum = $setup + '.sha256'
if (Test-Path -LiteralPath $checksum) { Remove-Item -LiteralPath $checksum }
& $CompilerPath /Q "/DAppVersion=$Version" "/DPublishDir=$publish" (Join-Path $root 'installer/DesktopPlanner.iss')
if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
if ($SigningThumbprint) { Sign-ReleaseFile $setup }
$hash = (Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText($checksum, "$hash  $([IO.Path]::GetFileName($setup))`n")
Write-Host "Installer ready: $setup"
