<#
.SYNOPSIS
    Runs AssetStudio's synthetic benchmark suite and emits JSON + Markdown reports.
.DESCRIPTION
    With the default -Profile Legacy, runs the original end-to-end synthetic benchmark harness and writes
    benchmark-report.json and benchmark-summary.md. With any large-scale profile (Smoke, Small, Medium, Large,
    Extreme, Stress, or Endurance), runs the configurable large-scale synthetic benchmark profile and writes
    large-scale-report.json and large-scale-summary.md, clearly reporting any scenarios skipped for insufficient
    host capacity and failing if any executed scenario fails.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $false)]
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",

    [Parameter(Mandatory = $false)]
    [ValidateRange(1, 128)]
    [int]$Files = 12,

    [Parameter(Mandatory = $false)]
    [ValidateRange(1, 500)]
    [int]$AssetsPerFile = 40,

    [Parameter(Mandatory = $false)]
    [ValidateRange(32, 65536)]
    [int]$PayloadBytes = 256,

    [Parameter(Mandatory = $false)]
    [ValidateRange(1, 128)]
    [int]$MeshCount = 12,

    [Parameter(Mandatory = $false)]
    [ValidateRange(2, 64)]
    [int]$MeshSubdivisions = 16,

    [Parameter(Mandatory = $false)]
    [ValidateRange(0, 10)]
    [int]$WarmupIterations = 1,

    [Parameter(Mandatory = $false)]
    [ValidateRange(1, 50)]
    [int]$Iterations = 5,

    [Parameter(Mandatory = $false)]
    [string]$OutputDir = "",

    [Parameter(Mandatory = $false)]
    [switch]$NoBuild,

    [Parameter(Mandatory = $false)]
    [ValidateSet("Legacy", "Smoke", "Small", "Medium", "Large", "Extreme", "Stress", "Endurance")]
    [string]$Profile = "Legacy",

    [Parameter(Mandatory = $false)]
    [long]$AssetCount = 0,

    [Parameter(Mandatory = $false)]
    [string]$LogicalSize = "",

    [Parameter(Mandatory = $false)]
    [string]$Layout = "",

    [Parameter(Mandatory = $false)]
    [ValidateSet("", "AddressingCapacity", "SparseFiles", "MaterializedThroughput")]
    [string]$StorageMode = "",

    [Parameter(Mandatory = $false)]
    [string]$Seed = "",

    [Parameter(Mandatory = $false)]
    [int]$EnduranceSeconds = 0,

    [Parameter(Mandatory = $false)]
    [int]$MaxParallelThreads = 1
)

$ErrorActionPreference = "Stop"

if ($AssetCount -lt 0) {
    throw "AssetCount must be zero (profile default) or a positive integer."
}
if ($EnduranceSeconds -lt 0) {
    throw "EnduranceSeconds must be zero (profile default) or a positive integer."
}
if ($MaxParallelThreads -lt 1) {
    throw "MaxParallelThreads must be at least 1."
}

function Format-LogicalBytes {
    param([long]$Bytes)
    $invariant = [System.Globalization.CultureInfo]::InvariantCulture
    if ($Bytes -ge 1099511627776L) {
        return ($Bytes / 1099511627776.0).ToString("0.##", $invariant) + " TiB"
    }
    if ($Bytes -ge 1073741824L) {
        return ($Bytes / 1073741824.0).ToString("0.##", $invariant) + " GiB"
    }
    if ($Bytes -ge 1048576L) {
        return ($Bytes / 1048576.0).ToString("0.##", $invariant) + " MiB"
    }
    if ($Bytes -ge 1024L) {
        return ($Bytes / 1024.0).ToString("0.##", $invariant) + " KiB"
    }
    return $Bytes.ToString($invariant) + " B"
}

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$testProject = Join-Path $repoRoot "AssetStudio.Tests/AssetStudio.Tests.csproj"

if (-not (Test-Path -LiteralPath $testProject)) {
    throw "Test project not found at '$testProject'."
}

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot "benchmark-results"
}
else {
    $OutputDir = [System.IO.Path]::GetFullPath($OutputDir)
}

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

$invariant = [System.Globalization.CultureInfo]::InvariantCulture
$isLegacyProfile = $Profile -eq "Legacy"
$envOverrides = [ordered]@{}

if ($isLegacyProfile) {
    $envOverrides["ASSETSTUDIO_BENCHMARK_OUTPUT_DIR"] = $OutputDir
    $envOverrides["ASSETSTUDIO_BENCHMARK_FILES"] = $Files.ToString($invariant)
    $envOverrides["ASSETSTUDIO_BENCHMARK_ASSETS_PER_FILE"] = $AssetsPerFile.ToString($invariant)
    $envOverrides["ASSETSTUDIO_BENCHMARK_PAYLOAD_BYTES"] = $PayloadBytes.ToString($invariant)
    $envOverrides["ASSETSTUDIO_BENCHMARK_MESHES"] = $MeshCount.ToString($invariant)
    $envOverrides["ASSETSTUDIO_BENCHMARK_MESH_SUBDIV"] = $MeshSubdivisions.ToString($invariant)
    $envOverrides["ASSETSTUDIO_BENCHMARK_WARMUP"] = $WarmupIterations.ToString($invariant)
    $envOverrides["ASSETSTUDIO_BENCHMARK_ITERATIONS"] = $Iterations.ToString($invariant)
}
else {
    $envOverrides["ASSETSTUDIO_SCALE_PROFILE"] = $Profile
    $envOverrides["ASSETSTUDIO_SCALE_OUTPUT_DIR"] = $OutputDir

    if ($AssetCount -gt 0) {
        $envOverrides["ASSETSTUDIO_SCALE_ASSET_COUNT"] = $AssetCount.ToString($invariant)
    }
    if (-not [string]::IsNullOrWhiteSpace($LogicalSize)) {
        $envOverrides["ASSETSTUDIO_SCALE_LOGICAL_SIZE"] = $LogicalSize.Trim()
    }
    if (-not [string]::IsNullOrWhiteSpace($Layout)) {
        $envOverrides["ASSETSTUDIO_SCALE_LAYOUT"] = $Layout.Trim()
    }
    if (-not [string]::IsNullOrWhiteSpace($StorageMode)) {
        $envOverrides["ASSETSTUDIO_SCALE_STORAGE_MODE"] = $StorageMode.Trim()
    }
    if (-not [string]::IsNullOrWhiteSpace($Seed)) {
        $envOverrides["ASSETSTUDIO_SCALE_SEED"] = $Seed.Trim()
    }
    if ($EnduranceSeconds -gt 0) {
        $envOverrides["ASSETSTUDIO_SCALE_ENDURANCE_SECONDS"] = $EnduranceSeconds.ToString($invariant)
    }
    if ($PSBoundParameters.ContainsKey("WarmupIterations")) {
        $envOverrides["ASSETSTUDIO_BENCHMARK_WARMUP"] = $WarmupIterations.ToString($invariant)
    }
    if ($PSBoundParameters.ContainsKey("Iterations")) {
        $envOverrides["ASSETSTUDIO_BENCHMARK_ITERATIONS"] = $Iterations.ToString($invariant)
    }
}

$previousEnv = @{}
foreach ($key in $envOverrides.Keys) {
    $previousEnv[$key] = [System.Environment]::GetEnvironmentVariable($key)
    [System.Environment]::SetEnvironmentVariable($key, $envOverrides[$key])
}

try {
    if ($isLegacyProfile) {
        $dotnetArgs = @(
            "test",
            $testProject,
            "-c", $Configuration,
            "--filter", "FullyQualifiedName~SyntheticBenchmarkHarness_RunsEndToEndAndVerifiesIntegrity",
            "--logger", "console;verbosity=normal"
        )
        if ($NoBuild) {
            $dotnetArgs += "--no-build"
        }
        if ($PSBoundParameters.ContainsKey("MaxParallelThreads")) {
            $dotnetArgs += "--"
            $dotnetArgs += "xunit.maxParallelThreads=$($MaxParallelThreads.ToString($invariant))"
        }

        Write-Host "[bench] Running AssetStudio synthetic benchmark suite ($Files files x $AssetsPerFile assets, $MeshCount meshes, $WarmupIterations warmup + $Iterations iterations)..."
        & dotnet @dotnetArgs
        if ($LASTEXITCODE -ne 0) {
            throw "Synthetic benchmark execution failed with exit code $LASTEXITCODE."
        }

        $jsonPath = Join-Path $OutputDir "benchmark-report.json"
        $mdPath = Join-Path $OutputDir "benchmark-summary.md"

        if (-not (Test-Path -LiteralPath $jsonPath)) {
            throw "Expected JSON benchmark report was not written: '$jsonPath'."
        }

        $report = Get-Content -LiteralPath $jsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if (-not $report.integrity.integrityVerified -or $report.integrity.failedExports -ne 0) {
            throw "Benchmark integrity verification failed: $($report.integrity.failureReason)"
        }

        if (Test-Path -LiteralPath $mdPath) {
            Write-Host ""
            Get-Content -LiteralPath $mdPath -Raw -Encoding UTF8 | Write-Host
        }

        Write-Host "[bench] Reports written to:"
        Write-Host "  JSON:     $jsonPath"
        Write-Host "  Markdown: $mdPath"
    }
    else {
        $dotnetArgs = @(
            "test",
            $testProject,
            "-c", $Configuration,
            "--filter", "FullyQualifiedName~LargeScaleBenchmarkProfile_RunsConfiguredProfileAndWritesReport",
            "--logger", "console;verbosity=normal"
        )
        if ($NoBuild) {
            $dotnetArgs += "--no-build"
        }
        $dotnetArgs += "--"
        $dotnetArgs += "xunit.maxParallelThreads=$($MaxParallelThreads.ToString($invariant))"

        Write-Host "[bench] Running AssetStudio large-scale benchmark profile '$Profile' (output: $OutputDir, maxParallelThreads: $MaxParallelThreads)..."
        & dotnet @dotnetArgs
        if ($LASTEXITCODE -ne 0) {
            throw "Large-scale benchmark execution failed with exit code $LASTEXITCODE."
        }

        $jsonPath = Join-Path $OutputDir "large-scale-report.json"
        $mdPath = Join-Path $OutputDir "large-scale-summary.md"

        if (-not (Test-Path -LiteralPath $jsonPath)) {
            throw "Expected JSON large-scale benchmark report was not written: '$jsonPath'."
        }
        if (-not (Test-Path -LiteralPath $mdPath)) {
            throw "Expected Markdown large-scale benchmark report was not written: '$mdPath'."
        }

        $report = Get-Content -LiteralPath $jsonPath -Raw -Encoding UTF8 | ConvertFrom-Json

        Write-Host ""
        Get-Content -LiteralPath $mdPath -Raw -Encoding UTF8 | Write-Host

        $entries = @()
        if ($null -ne $report.PSObject.Properties["entries"] -and $null -ne $report.entries) {
            $entries = @($report.entries)
        }

        $skippedEntries = @($entries | Where-Object { ([string]$_.status -eq "NotExecutedInsufficientCapacity") -or ([string]$_.status -eq "2") })
        if ($skippedEntries.Count -gt 0) {
            Write-Host "[bench] Scenarios not executed due to insufficient host capacity ($($skippedEntries.Count)):"
            foreach ($entry in $skippedEntries) {
                $layoutText = if (-not [string]::IsNullOrWhiteSpace($entry.layout)) { $entry.layout } else { "-" }
                $sizeText = if ($null -ne $entry.PSObject.Properties["logicalSizeBytes"] -and $null -ne $entry.logicalSizeBytes) { Format-LogicalBytes ([long]$entry.logicalSizeBytes) } else { "-" }
                $reasonText = if (-not [string]::IsNullOrWhiteSpace($entry.unavailableReason)) { $entry.unavailableReason } else { "Insufficient host capacity." }
                Write-Host "  - $($entry.scenarioId) [$($entry.executionKind), layout=$layoutText, assets=$($entry.assetCount), logicalSize=$sizeText]: $reasonText"
            }
        }

        $failedEntries = @($entries | Where-Object { ([string]$_.status -eq "Failed") -or ([string]$_.status -eq "1") })
        $passProp = $report.PSObject.Properties["allExecutedScenariosPassed"]
        $explicitlyFailed = ($null -ne $passProp) -and (-not [bool]$passProp.Value)

        Write-Host "[bench] Reports written to:"
        Write-Host "  JSON:     $jsonPath"
        Write-Host "  Markdown: $mdPath"

        if ($explicitlyFailed -or $failedEntries.Count -gt 0) {
            if ($failedEntries.Count -gt 0) {
                $details = @($failedEntries | ForEach-Object {
                    $reason = if (-not [string]::IsNullOrWhiteSpace($_.integrityDetails)) { $_.integrityDetails } else { "execution or integrity check failed" }
                    "$($_.scenarioId): $reason"
                })
                throw "Large-scale benchmark failed for $($failedEntries.Count) executed scenario(s): $($details -join '; ')"
            }
            throw "Large-scale benchmark report marked allExecutedScenariosPassed as false."
        }
    }
}
finally {
    foreach ($key in $previousEnv.Keys) {
        [System.Environment]::SetEnvironmentVariable($key, $previousEnv[$key])
    }
}
