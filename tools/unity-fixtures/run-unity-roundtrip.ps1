<#
.SYNOPSIS
    Runs end-to-end Unity project roundtrip verification for Built-in, URP, and HDRP projects.
.DESCRIPTION
    Discovers installed Unity Editors (explicit -UnityEditorExe, -UnityEditorsDir, $env:UNITY_EDITOR_EXE,
    $env:UNITY_EDITORS, Unity Hub editors-v2.json/editors.json, or standard OS install folders).
    When Unity Editor is available, runs batchmode import + UnitySrpRoundtripVerifier.Run and verifies logs and reports.
    When Unity Editor is not installed and -RequireUnityEditor is not set, invokes AssetStudio.CLI unity-roundtrip
    for honest offline integrity verification (OfflineValidatedEditorNotInstalled).
#>
[CmdletBinding()]
param(
    [string[]]$ProjectDirectories = @(),
    [string]$UnityEditorExe = "",
    [string]$UnityEditorsDir = "",
    [string[]]$Pipelines = @("builtin", "urp", "hdrp"),
    [string[]]$UnityVersions = @("2022.3.62f3", "6000.0.85f2", "6000.3.18f1", "6000.7.1f1"),
    [string]$WorkDir = "",
    [string]$ReportDir = "",
    [switch]$RequireUnityEditor,
    [switch]$SkipExportFixtures
)

$ErrorActionPreference = "Stop"

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = (Resolve-Path (Join-Path $ScriptDir "..\..")).Path
$VerifierSource = Join-Path $ScriptDir "SrpRoundtrip\Editor\UnitySrpRoundtripVerifier.cs"

if ([string]::IsNullOrWhiteSpace($WorkDir)) {
    $WorkDir = Join-Path ([System.IO.Path]::GetTempPath()) "as-unity-roundtrip"
}
if ([string]::IsNullOrWhiteSpace($ReportDir)) {
    $ReportDir = Join-Path $WorkDir "reports"
}
$LogsDir = Join-Path $WorkDir "logs"
New-Item -ItemType Directory -Force -Path $WorkDir, $ReportDir, $LogsDir | Out-Null

function Resolve-UnityEditorForVersion {
    param([string]$TargetVersion)

    if (-not [string]::IsNullOrWhiteSpace($UnityEditorExe) -and (Test-Path -LiteralPath $UnityEditorExe)) {
        return (Resolve-Path -LiteralPath $UnityEditorExe).Path
    }
    if (-not [string]::IsNullOrWhiteSpace($env:UNITY_EDITOR_EXE) -and (Test-Path -LiteralPath $env:UNITY_EDITOR_EXE)) {
        return (Resolve-Path -LiteralPath $env:UNITY_EDITOR_EXE).Path
    }

    $roots = New-Object System.Collections.Generic.List[string]
    if (-not [string]::IsNullOrWhiteSpace($UnityEditorsDir)) { $roots.Add($UnityEditorsDir) }
    if (-not [string]::IsNullOrWhiteSpace($env:UNITY_EDITORS)) { $roots.Add($env:UNITY_EDITORS) }
    if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
        $roots.Add((Join-Path $env:ProgramFiles "Unity\Hub\Editor"))
    }

    $candidates = New-Object System.Collections.Generic.List[object]
    foreach ($root in $roots) {
        if (-not (Test-Path -LiteralPath $root)) { continue }
        foreach ($dir in (Get-ChildItem -LiteralPath $root -Directory -ErrorAction SilentlyContinue)) {
            $exe = Join-Path $dir.FullName "Editor\Unity.exe"
            if (-not (Test-Path -LiteralPath $exe)) {
                $exe = Join-Path $dir.FullName "Editor\Unity"
            }
            if (Test-Path -LiteralPath $exe) {
                $candidates.Add([PSCustomObject]@{ Version = $dir.Name; Path = $exe })
            }
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($env:APPDATA)) {
        foreach ($hubFile in @("editors-v2.json", "editors.json")) {
            $hubJson = Join-Path $env:APPDATA "UnityHub\$hubFile"
            if (-not (Test-Path -LiteralPath $hubJson)) { continue }
            try {
                $parsed = Get-Content -LiteralPath $hubJson -Raw | ConvertFrom-Json
                if ($null -ne $parsed.data) {
                    foreach ($item in $parsed.data) {
                        $loc = $item.location
                        if ($loc -is [array] -and $loc.Count -gt 0) { $loc = $loc[0] }
                        if (-not [string]::IsNullOrWhiteSpace($loc) -and (Test-Path -LiteralPath $loc)) {
                            $candidates.Add([PSCustomObject]@{ Version = [string]$item.version; Path = [string]$loc })
                        }
                    }
                }
            }
            catch {
            }
        }
    }

    if ($candidates.Count -eq 0) { return $null }
    if (-not [string]::IsNullOrWhiteSpace($TargetVersion)) {
        $exact = $candidates | Where-Object { $_.Version -eq $TargetVersion } | Select-Object -First 1
        if ($null -ne $exact) { return $exact.Path }
        $parts = $TargetVersion.Split('.')
        if ($parts.Length -ge 2) {
            $prefix = "$($parts[0]).$($parts[1])."
            $sameMinor = $candidates | Where-Object { $_.Version.StartsWith($prefix) } | Select-Object -First 1
            if ($null -ne $sameMinor) { return $sameMinor.Path }
        }
    }
    return ($candidates | Sort-Object Version -Descending | Select-Object -First 1).Path
}

function Get-ProjectUnityVersion {
    param([string]$ProjectDir)
    $pv = Join-Path $ProjectDir "ProjectSettings\ProjectVersion.txt"
    if (Test-Path -LiteralPath $pv) {
        foreach ($line in (Get-Content -LiteralPath $pv)) {
            if ($line -match '^\s*m_EditorVersion:\s*(\S+)') {
                return $Matches[1]
            }
        }
    }
    return ""
}

$targets = New-Object System.Collections.Generic.List[object]

if ($ProjectDirectories.Count -gt 0) {
    foreach ($dir in $ProjectDirectories) {
        $full = (Resolve-Path -LiteralPath $dir).Path
        $ver = Get-ProjectUnityVersion -ProjectDir $full
        $name = Split-Path -Leaf $full
        $pipe = "auto"
        if ($name -match '(?i)hdrp') { $pipe = "hdrp" }
        elseif ($name -match '(?i)urp') { $pipe = "urp" }
        elseif ($name -match '(?i)builtin') { $pipe = "builtin" }
        $targets.Add([PSCustomObject]@{ Name = $name; Pipeline = $pipe; Version = $ver; Path = $full })
    }
}
else {
    $projectsRoot = Join-Path $WorkDir "projects"
    if (-not $SkipExportFixtures) {
        Write-Host "== Exporting Built-in, URP, and HDRP fixtures via AssetStudio.Tests"
        $env:ASSETSTUDIO_SRP_ROUNDTRIP_EXPORT_DIR = $projectsRoot
        $env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = "1"
        & dotnet test (Join-Path $RepoRoot "AssetStudio.Tests\AssetStudio.Tests.csproj") -c Release --disable-build-servers --filter "FullyQualifiedName~UnityEditorSrpRoundtripTests"
        if ($LASTEXITCODE -ne 0) {
            throw "Fixture export failed with exit code $LASTEXITCODE"
        }
    }

    foreach ($ver in $UnityVersions) {
        foreach ($pipe in $Pipelines) {
            $proj = Join-Path $projectsRoot "srp-$pipe-$ver"
            if (Test-Path -LiteralPath $proj) {
                $targets.Add([PSCustomObject]@{ Name = "srp-$pipe-$ver"; Pipeline = $pipe; Version = $ver; Path = $proj })
            }
        }
    }
}

if ($targets.Count -eq 0) {
    throw "No Unity project directories found to verify."
}

$cliProject = Join-Path $RepoRoot "AssetStudio.CLI\AssetStudio.CLI.csproj"
$failures = 0

foreach ($target in $targets) {
    $reportFile = Join-Path $ReportDir "$($target.Name).integrity.json"
    $editorExe = Resolve-UnityEditorForVersion -TargetVersion $target.Version

    if ($null -ne $editorExe) {
        Write-Host "== [$($target.Name)] Running real Unity Editor roundtrip via AssetStudio.CLI unity-roundtrip ($editorExe)"
        $cliArgs = @("run", "--project", $cliProject, "-c", "Release", "--no-restore", "--", "unity-roundtrip", $target.Path, "--unity-editor-exe", $editorExe, "--require-editor", "--report", $reportFile)
        & dotnet @cliArgs
        if ($LASTEXITCODE -ne 0) {
            Write-Error "Unity Editor roundtrip verification failed for $($target.Name). Report: $reportFile"
            $failures++
        }
    }
    else {
        if ($RequireUnityEditor) {
            Write-Error "Unity Editor not installed for $($target.Name) (target version '$($target.Version)') and -RequireUnityEditor was specified."
            $failures++
            continue
        }

        Write-Host "== [$($target.Name)] Unity Editor not installed; running honest offline validation via AssetStudio.CLI unity-roundtrip"
        $cliArgs = @("run", "--project", $cliProject, "-c", "Release", "--no-restore", "--", "unity-roundtrip", $target.Path, "--report", $reportFile)
        & dotnet @cliArgs
        if ($LASTEXITCODE -ne 0) {
            Write-Error "Offline integrity validation failed for $($target.Name). Report: $reportFile"
            $failures++
        }
    }
}

if ($failures -gt 0) {
    throw "Unity roundtrip completed with $failures failing project(s). Reports: $ReportDir"
}

Write-Host "All $($targets.Count) Unity roundtrip verification(s) succeeded. Reports: $ReportDir"
