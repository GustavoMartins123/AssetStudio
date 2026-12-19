<#
.SYNOPSIS
    Publishes, bundles native decoders, archives, smoke-tests, and checksums AssetStudio.CLI for Windows x64.
#>
[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",

    [string]$Runtime = "win-x64",

    [string]$Version = "",

    [string]$OutputDir = "",

    [string]$DistDir = "dist",

    [string[]]$FixturePath = @(),

    [switch]$SkipNative,

    [switch]$SkipSmokeTest,

    [switch]$NoRestore
)

$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$CliProject = Join-Path $RepoRoot "AssetStudio.CLI\AssetStudio.CLI.csproj"

function Find-MSBuild {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path -LiteralPath $vswhere) {
        $installPath = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -property installationPath
        if ($installPath) {
            $candidate = Join-Path $installPath "MSBuild\Current\Bin\MSBuild.exe"
            if (Test-Path -LiteralPath $candidate) {
                return $candidate
            }
        }
    }

    $pathCommand = Get-Command "msbuild" -ErrorAction SilentlyContinue
    if ($pathCommand) {
        return $pathCommand.Source
    }

    $candidates = @(
        "${env:ProgramFiles}\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe",
        "${env:ProgramFiles}\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\MSBuild.exe",
        "${env:ProgramFiles}\Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\MSBuild.exe",
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2019\Community\MSBuild\Current\Bin\MSBuild.exe",
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2019\Professional\MSBuild\Current\Bin\MSBuild.exe",
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2019\Enterprise\MSBuild\Current\Bin\MSBuild.exe"
    )

    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate) {
            return $candidate
        }
    }

    throw "msbuild was not found via vswhere, PATH, or Visual Studio installation paths. Build Texture2DDecoderNative first or rerun with -SkipNative."
}

function Get-DefaultReleaseVersion {
    param([string]$RepoRootPath)

    $propsPath = Join-Path $RepoRootPath "Directory.Build.props"
    if (-not (Test-Path -LiteralPath $propsPath)) {
        return ""
    }

    try {
        [xml]$propsXml = Get-Content -LiteralPath $propsPath
        $candidate = $propsXml.Project.PropertyGroup.DefaultReleaseVersion |
            Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
            Select-Object -First 1
        if ([string]::IsNullOrWhiteSpace($candidate)) {
            return ""
        }
        return ($candidate.Trim() -replace '^[vV]+(?=[0-9])', '')
    }
    catch {
        return ""
    }
}

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = "dist-cli/AssetStudio.CLI-$Runtime"
}

$NativeArchFolder = if ($Runtime -match '(^|-)x86$') {
    "x86"
}
elseif ($Runtime -match '(^|-)arm64$') {
    "arm64"
}
else {
    "x64"
}
$NativePlatform = switch ($NativeArchFolder) {
    "x86"   { "Win32" }
    "arm64" { "ARM64" }
    default { "x64" }
}

$ResolvedOutputDir = if ([System.IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $RepoRoot $OutputDir }
$ResolvedDistDir = if ([System.IO.Path]::IsPathRooted($DistDir)) { $DistDir } else { Join-Path $RepoRoot $DistDir }

if ([string]::IsNullOrWhiteSpace($Version)) {
    if (-not [string]::IsNullOrWhiteSpace($env:RELEASE_VERSION)) {
        $Version = $env:RELEASE_VERSION.Trim()
    }
    else {
        $defaultVersion = Get-DefaultReleaseVersion -RepoRootPath $RepoRoot
        $Version = if (-not [string]::IsNullOrWhiteSpace($defaultVersion)) { $defaultVersion } else { "dev" }
    }
}
$Version = ($Version.Trim() -replace '^[vV]+(?=[0-9])', '')

if (-not $SkipNative) {
    $msbuildExe = Find-MSBuild
    & $msbuildExe (Join-Path $RepoRoot "Texture2DDecoderNative\Texture2DDecoderNative.vcxproj") "/p:Configuration=$Configuration" "/p:Platform=$NativePlatform" "/m" "/nr:false" "/verbosity:minimal"
    if ($LASTEXITCODE -ne 0) { throw "MSBuild Texture2DDecoderNative failed with exit code $LASTEXITCODE." }
}

$nativeCandidates = @(
    (Join-Path $RepoRoot "Texture2DDecoderNative\bin\$NativePlatform\$Configuration\Texture2DDecoderNative.dll"),
    (Join-Path $RepoRoot "Texture2DDecoderNative\bin\$NativePlatform\Release\Texture2DDecoderNative.dll"),
    (Join-Path $RepoRoot "Texture2DDecoderNative\bin\$NativeArchFolder\$Configuration\Texture2DDecoderNative.dll"),
    (Join-Path $RepoRoot "Texture2DDecoderNative\bin\$NativeArchFolder\Release\Texture2DDecoderNative.dll")
)
$NativeDll = $nativeCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if ([string]::IsNullOrWhiteSpace($NativeDll)) {
    throw "Required native decoder not found for runtime '$Runtime' ($NativePlatform): '$($nativeCandidates[0])'."
}

if (Test-Path -LiteralPath $ResolvedOutputDir) {
    Remove-Item -LiteralPath $ResolvedOutputDir -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $ResolvedOutputDir | Out-Null
New-Item -ItemType Directory -Force -Path $ResolvedDistDir | Out-Null

if (-not $NoRestore) {
    & dotnet restore $CliProject "-p:RuntimeIdentifier=$Runtime" --locked-mode
    if ($LASTEXITCODE -ne 0) { throw "dotnet restore AssetStudio.CLI failed with exit code $LASTEXITCODE." }
}

$publishArgs = @(
    "publish", $CliProject,
    "-c", $Configuration,
    "-p:RuntimeIdentifier=$Runtime",
    "--self-contained", "true",
    "--no-restore",
    "--disable-build-servers",
    "-o", $ResolvedOutputDir
)
if ($Version -ne "dev") {
    $publishArgs += "-p:ReleaseVersion=$Version"
}

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish AssetStudio.CLI failed with exit code $LASTEXITCODE." }

$nativeTargetDir = Join-Path $ResolvedOutputDir $NativeArchFolder
New-Item -ItemType Directory -Force -Path $nativeTargetDir | Out-Null
Copy-Item -LiteralPath $NativeDll -Destination (Join-Path $nativeTargetDir "Texture2DDecoderNative.dll") -Force

Get-ChildItem -LiteralPath $ResolvedOutputDir -Filter *.pdb -Recurse | Remove-Item -Force

$zipName = "AssetStudio.CLI-$Runtime-$Version.zip"
$zipPath = Join-Path $ResolvedDistDir $zipName
if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}
Compress-Archive -Path (Join-Path $ResolvedOutputDir "*") -DestinationPath $zipPath -CompressionLevel Optimal -Force

if (-not $SkipSmokeTest) {
    $unpackDir = Join-Path ([System.IO.Path]::GetTempPath()) ("AssetStudio_CliPkg_" + [Guid]::NewGuid().ToString("N"))
    try {
        Expand-Archive -LiteralPath $zipPath -DestinationPath $unpackDir -Force
        $smokeScript = Join-Path $PSScriptRoot "smoke-test-cli.ps1"
        $fixturesToRun = @($FixturePath | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        if ($fixturesToRun.Count -eq 0) {
            $smokeArgs = @{
                CliExecutable        = (Join-Path $unpackDir "AssetStudio.CLI.exe")
                RequireNativeDecoder = $true
            }
            if ($Version -ne "dev") {
                $smokeArgs["ExpectedVersion"] = $Version
            }
            & $smokeScript @smokeArgs
        }
        else {
            foreach ($fixtureItem in $fixturesToRun) {
                $smokeArgs = @{
                    CliExecutable        = (Join-Path $unpackDir "AssetStudio.CLI.exe")
                    RequireNativeDecoder = $true
                }
                if ($Version -ne "dev") {
                    $smokeArgs["ExpectedVersion"] = $Version
                }
                $resolvedFixture = if ([System.IO.Path]::IsPathRooted($fixtureItem)) { $fixtureItem } else { Join-Path $RepoRoot $fixtureItem }
                $smokeArgs["FixturePath"] = $resolvedFixture
                & $smokeScript @smokeArgs
            }
        }
    }
    finally {
        if (Test-Path -LiteralPath $unpackDir) {
            Remove-Item -LiteralPath $unpackDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

$zipFiles = @(Get-ChildItem -LiteralPath $ResolvedDistDir -Filter "*.zip" | Sort-Object Name)
if ($zipFiles.Count -eq 0) {
    throw "No .zip archives found in '$ResolvedDistDir'."
}

$checksumLines = foreach ($file in $zipFiles) {
    $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $($file.Name)"
}
$checksumPath = Join-Path $ResolvedDistDir "SHA256SUMS-$Runtime.txt"
[System.IO.File]::WriteAllLines($checksumPath, $checksumLines, (New-Object System.Text.UTF8Encoding($false)))

# Self-verify every recorded SHA-256 entry against disk
foreach ($line in [System.IO.File]::ReadAllLines($checksumPath)) {
    if ([string]::IsNullOrWhiteSpace($line)) { continue }
    $parts = $line -split '\s{2,}', 2
    if ($parts.Count -ne 2) { throw "Malformed SHA-256 line: '$line'" }
    $expectedHash = $parts[0].Trim().ToLowerInvariant()
    $targetFile = Join-Path $ResolvedDistDir $parts[1].Trim()
    if (-not (Test-Path -LiteralPath $targetFile)) { throw "Checksummed artifact missing: '$targetFile'" }
    $actualHash = (Get-FileHash -LiteralPath $targetFile -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualHash -ne $expectedHash) {
        throw "SHA-256 mismatch for '$($parts[1])': expected $expectedHash, got $actualHash."
    }
}

Write-Host "[package] Verified checksums in ${checksumPath}:"
Get-Content -LiteralPath $checksumPath
Get-Item -LiteralPath $zipPath | Select-Object Name, Length
