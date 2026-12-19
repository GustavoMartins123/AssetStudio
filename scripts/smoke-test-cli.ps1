<#
.SYNOPSIS
    End-to-end smoke test for a packaged AssetStudio.CLI binary on Windows.
.DESCRIPTION
    Verifies native decoder bundling (optional/recommended), --help, --version, scan, list,
    export --report, export --json, batch-export --json --report, export-object --json --report,
    stdout JSON purity vs stderr diagnostics during partial failure (exit 3), invalid args (exit 2),
    missing path failure (exit 1), and optional real compressed-texture + scene GLB export.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$CliExecutable,

    [Parameter(Mandatory = $false)]
    [string]$ExpectedVersion = "",

    [Parameter(Mandatory = $false)]
    [switch]$RequireNativeDecoder,

    [Parameter(Mandatory = $false)]
    [string]$FixturePath = ""
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path -LiteralPath $CliExecutable)) {
    throw "CLI executable not found: '$CliExecutable'."
}

$resolvedCli = (Resolve-Path -LiteralPath $CliExecutable).Path
$cliDir = Split-Path -Parent $resolvedCli

if ($RequireNativeDecoder) {
    $nativeDll = Join-Path $cliDir "x64\Texture2DDecoderNative.dll"
    if (-not (Test-Path -LiteralPath $nativeDll) -or (Get-Item -LiteralPath $nativeDll).Length -le 0) {
        throw "Required native texture decoder missing or empty: '$nativeDll'."
    }
    Write-Host "[smoke] Verified native decoder: $nativeDll"
}

function Format-ProcessArg([string]$arg) {
    if ([string]::IsNullOrEmpty($arg)) { return '""' }
    if ($arg -match '[\s"]') {
        return '"' + ($arg -replace '(\\*)"', '$1$1\"' -replace '(\\+)$', '$1$1') + '"'
    }
    return $arg
}

function Invoke-Cli([string[]]$cliArgs) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $resolvedCli
    $psi.Arguments = ($cliArgs | ForEach-Object { Format-ProcessArg $_ }) -join ' '
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8

    $proc = [System.Diagnostics.Process]::Start($psi)
    $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
    $stderrTask = $proc.StandardError.ReadToEndAsync()
    $proc.WaitForExit()
    return [pscustomobject]@{
        ExitCode = $proc.ExitCode
        StdOut   = $stdoutTask.GetAwaiter().GetResult()
        StdErr   = $stderrTask.GetAwaiter().GetResult()
    }
}

function Write-AlignedString([System.IO.BinaryWriter]$bw, [System.IO.MemoryStream]$ms, [string]$text) {
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($text)
    $bw.Write([int]$bytes.Length)
    $bw.Write($bytes)
    while (($ms.Position % 4) -ne 0) {
        $bw.Write([byte]0)
    }
}

function New-SyntheticTextAssetSerializedFile([hashtable[]]$assets) {
    $headerSize = 48
    $blobs = New-Object System.Collections.Generic.List[byte[]]
    foreach ($asset in $assets) {
        $bms = New-Object System.IO.MemoryStream
        $bbw = New-Object System.IO.BinaryWriter($bms, [System.Text.Encoding]::UTF8)
        Write-AlignedString $bbw $bms $asset.Name
        Write-AlignedString $bbw $bms $asset.Script
        $bbw.Flush()
        $blobs.Add($bms.ToArray())
        $bbw.Dispose()
        $bms.Dispose()
    }

    $ms = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter($ms, [System.Text.Encoding]::UTF8)
    $bw.Write((New-Object byte[] $headerSize))
    $bw.Write([System.Text.Encoding]::ASCII.GetBytes("2022.3.20f1`0"))
    $bw.Write([int]19) # StandaloneWindows64
    $bw.Write([bool]$false) # no TypeTrees
    $bw.Write([int]1) # type count
    $bw.Write([int]49) # TextAsset
    $bw.Write([bool]$false) # stripped
    $bw.Write([int16]-1) # script type index
    $bw.Write((New-Object byte[] 16)) # old type hash

    $bw.Write([int]$blobs.Count)
    [long]$start = 0
    for ($i = 0; $i -lt $blobs.Count; $i++) {
        while (($ms.Position % 4) -ne 0) { $bw.Write([byte]0) }
        $bw.Write([long]$assets[$i].PathId)
        $bw.Write([long]$start)
        $bw.Write([uint32]$blobs[$i].Length)
        $bw.Write([int]0)
        $start += ($blobs[$i].Length + 7) -band (-bnot 7)
    }

    $bw.Write([int]0) # script types
    $bw.Write([int]0) # externals
    $bw.Write([int]0) # ref types
    $bw.Write([byte]0) # user information

    [uint32]$metadataSize = [uint32]($ms.Position - $headerSize)
    while (($ms.Position % 16) -ne 0) { $bw.Write([byte]0) }
    [long]$dataOffset = $ms.Position
    foreach ($blob in $blobs) {
        $bw.Write($blob)
        while ((($ms.Position - $dataOffset) % 8) -ne 0) { $bw.Write([byte]0) }
    }

    $bw.Flush()
    $bytes = $ms.ToArray()
    $bw.Dispose()
    $ms.Dispose()

    function Write-UInt32BE([byte[]]$buf, [int]$offset, [uint32]$val) {
        $buf[$offset + 0] = [byte](($val -shr 24) -band 0xFF)
        $buf[$offset + 1] = [byte](($val -shr 16) -band 0xFF)
        $buf[$offset + 2] = [byte](($val -shr 8) -band 0xFF)
        $buf[$offset + 3] = [byte]($val -band 0xFF)
    }
    function Write-Int64BE([byte[]]$buf, [int]$offset, [long]$val) {
        for ($b = 0; $b -lt 8; $b++) {
            $shift = 56 - ($b * 8)
            $buf[$offset + $b] = [byte](($val -shr $shift) -band 0xFF)
        }
    }

    Write-UInt32BE $bytes 8 22
    Write-UInt32BE $bytes 20 $metadataSize
    Write-Int64BE  $bytes 24 ([long]$bytes.Length)
    Write-Int64BE  $bytes 32 $dataOffset
    return ,$bytes
}

$tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("AssetStudio_CliSmoke_" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $tempRoot | Out-Null

try {
    # 1. --help & subcommand help
    Write-Host "[smoke] Checking --help, export-scene --help, and update --help..."
    $helpRes = Invoke-Cli @("--help")
    if ($helpRes.ExitCode -ne 0) { throw "--help failed with exit code $($helpRes.ExitCode). StdErr: $($helpRes.StdErr)" }
    if ($helpRes.StdOut -notmatch "AssetStudio\.CLI" -or $helpRes.StdOut -notmatch "export-scene" -or $helpRes.StdOut -notmatch "update") {
        throw "--help output did not contain expected AssetStudio.CLI / export-scene / update usage."
    }

    $sceneHelpRes = Invoke-Cli @("export-scene", "--help")
    if ($sceneHelpRes.ExitCode -ne 0 -or $sceneHelpRes.StdOut -notmatch "unity-project") {
        throw "export-scene --help failed or missing unity-project description."
    }

    $updateHelpRes = Invoke-Cli @("update", "--help")
    if ($updateHelpRes.ExitCode -ne 0 -or $updateHelpRes.StdOut -notmatch "--check" -or $updateHelpRes.StdOut -notmatch "--status") {
        throw "update --help failed or missing --check / --status options."
    }

    Write-Host "[smoke] Checking middleware-modules --format json and middleware/compute help..."
    $mwModulesRes = Invoke-Cli @("middleware-modules", "--format", "json")
    if ($mwModulesRes.ExitCode -ne 0 -or [string]::IsNullOrWhiteSpace($mwModulesRes.StdOut)) {
        throw "middleware-modules --format json failed with exit code $($mwModulesRes.ExitCode). StdErr: $($mwModulesRes.StdErr)"
    }
    $mwModulesJson = $mwModulesRes.StdOut | ConvertFrom-Json
    if ($mwModulesJson.schemaVersion -ne 1 -or $mwModulesJson.moduleCount -lt 5 -or $mwModulesJson.modules.Count -ne $mwModulesJson.moduleCount) {
        throw "Unexpected middleware-modules --format json payload: $($mwModulesRes.StdOut)"
    }
    $mwIds = @($mwModulesJson.modules | ForEach-Object { $_.moduleId })
    foreach ($expectedId in @("criware-audio", "external-auxiliary", "external-video", "fmod-audio", "wwise-audio")) {
        if ($mwIds -notcontains $expectedId) {
            throw "middleware-modules --format json missing expected module '$expectedId'."
        }
    }

    $mwInspectHelpRes = Invoke-Cli @("middleware-inspect", "--help")
    if ($mwInspectHelpRes.ExitCode -ne 0) {
        throw "middleware-inspect --help failed with exit code $($mwInspectHelpRes.ExitCode). StdErr: $($mwInspectHelpRes.StdErr)"
    }
    foreach ($flag in @("--key-profile", "--hca-subkey", "--fmod-key", "--fmod-xor-mode")) {
        if ($mwInspectHelpRes.StdOut -notmatch [regex]::Escape($flag)) {
            throw "middleware-inspect --help missing expected option '$flag'."
        }
    }

    $mwExportHelpRes = Invoke-Cli @("middleware-export", "--help")
    if ($mwExportHelpRes.ExitCode -ne 0) {
        throw "middleware-export --help failed with exit code $($mwExportHelpRes.ExitCode). StdErr: $($mwExportHelpRes.StdErr)"
    }
    foreach ($flag in @("--key-profile", "--hca-subkey", "--fmod-key", "--fmod-xor-mode", "--decode-audio")) {
        if ($mwExportHelpRes.StdOut -notmatch [regex]::Escape($flag)) {
            throw "middleware-export --help missing expected option '$flag'."
        }
    }

    $mwDemuxHelpRes = Invoke-Cli @("middleware-demux", "--help")
    if ($mwDemuxHelpRes.ExitCode -ne 0) {
        throw "middleware-demux --help failed with exit code $($mwDemuxHelpRes.ExitCode). StdErr: $($mwDemuxHelpRes.StdErr)"
    }
    foreach ($flag in @("--key-profile", "--hca-subkey", "--fmod-key", "--fmod-xor-mode", "--decode-audio")) {
        if ($mwDemuxHelpRes.StdOut -notmatch [regex]::Escape($flag)) {
            throw "middleware-demux --help missing expected option '$flag'."
        }
    }

    $computeHelpRes = Invoke-Cli @("compute", "inspect", "--help")
    if ($computeHelpRes.ExitCode -ne 0 -or $computeHelpRes.StdOut -notmatch "--platform" -or $computeHelpRes.StdOut -notmatch "--format") {
        throw "compute inspect --help failed or missing expected options."
    }

    Write-Host "[smoke] Checking offline update --status --json..."
    $updateStatusRes = Invoke-Cli @("update", "--status", "--json")
    if ($updateStatusRes.ExitCode -ne 0) { throw "update --status --json failed with exit code $($updateStatusRes.ExitCode). StdErr: $($updateStatusRes.StdErr)" }
    $updateStatusJson = $updateStatusRes.StdOut | ConvertFrom-Json
    if ($updateStatusJson.schemaVersion -ne 1 -or $updateStatusJson.status -ne "status" -or -not $updateStatusJson.currentVersion.StartsWith("v")) {
        throw "Unexpected update --status --json payload: $($updateStatusRes.StdOut)"
    }

    # 2. --version
    Write-Host "[smoke] Checking --version..."
    $verRes = Invoke-Cli @("--version")
    if ($verRes.ExitCode -ne 0) { throw "--version failed with exit code $($verRes.ExitCode)." }
    $verOut = $verRes.StdOut.Trim()
    if (-not $verOut.StartsWith("AssetStudio.CLI v")) { throw "Unexpected --version output: '$verOut'." }
    if (-not [string]::IsNullOrWhiteSpace($ExpectedVersion) -and -not $verOut.Contains($ExpectedVersion)) {
        throw "--version output '$verOut' did not contain expected version '$ExpectedVersion'."
    }
    Write-Host "[smoke] Version verified: $verOut"

    # Build synthetic serialized file
    $fixtureDir = Join-Path $tempRoot "fixture"
    New-Item -ItemType Directory -Force -Path $fixtureDir | Out-Null
    $syntheticFixturePath = Join-Path $fixtureDir "level0"
    $fixtureBytes = New-SyntheticTextAssetSerializedFile @(
        @{ PathId = [long]101; Name = "greeting"; Script = "hello-from-cli-smoke" },
        @{ PathId = [long]102; Name = "config";   Script = "mode=release" }
    )
    [System.IO.File]::WriteAllBytes($syntheticFixturePath, $fixtureBytes)

    # 3. scan --json
    Write-Host "[smoke] Checking scan --json..."
    $scanRes = Invoke-Cli @("scan", "--no-local-profiles", $fixtureDir, "--json")
    if ($scanRes.ExitCode -ne 0) { throw "scan failed with exit code $($scanRes.ExitCode). StdErr: $($scanRes.StdErr)" }
    $scanJson = $scanRes.StdOut | ConvertFrom-Json
    if ($scanJson.schemaVersion -ne 1 -or $scanJson.serializedFileCount -ne 1) {
        throw "Unexpected scan --json payload: $($scanRes.StdOut)"
    }

    # 4. list --json
    Write-Host "[smoke] Checking list --json..."
    $listRes = Invoke-Cli @("list", "--no-local-profiles", "--no-decompression-cache", $syntheticFixturePath, "--json")
    if ($listRes.ExitCode -ne 0) { throw "list failed with exit code $($listRes.ExitCode). StdErr: $($listRes.StdErr)" }
    $listJson = $listRes.StdOut | ConvertFrom-Json
    if ($listJson.schemaVersion -ne 1 -or $listJson.count -ne 2) {
        throw "Unexpected list --json payload: $($listRes.StdOut)"
    }

    # 5. export --type TextAsset --report <json>
    Write-Host "[smoke] Checking export --type TextAsset --report..."
    $outDir = Join-Path $tempRoot "out"
    $reportPath = Join-Path $tempRoot "report.json"
    $exportRes = Invoke-Cli @("export", "--no-local-profiles", "--no-decompression-cache", $syntheticFixturePath, "--output", $outDir, "--type", "TextAsset", "--report", $reportPath)
    if ($exportRes.ExitCode -ne 0) { throw "export failed with exit code $($exportRes.ExitCode). StdErr: $($exportRes.StdErr)" }

    $greetingFile = Join-Path $outDir "TextAsset\greeting.txt"
    $configFile = Join-Path $outDir "TextAsset\config.txt"
    if (-not (Test-Path -LiteralPath $greetingFile)) { throw "Expected exported file missing: $greetingFile" }
    if (-not (Test-Path -LiteralPath $configFile)) { throw "Expected exported file missing: $configFile" }
    if ((Get-Content -LiteralPath $greetingFile -Raw) -ne "hello-from-cli-smoke") { throw "Exported greeting.txt content mismatch." }
    if ((Get-Content -LiteralPath $configFile -Raw) -ne "mode=release") { throw "Exported config.txt content mismatch." }

    if (-not (Test-Path -LiteralPath $reportPath)) { throw "Expected report JSON missing: $reportPath" }
    $report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
    if ($report.schemaVersion -ne 1 -or $report.status -ne "Completed" -or $report.exportedCount -ne 2 -or $report.failedCount -ne 0) {
        throw "Unexpected export report: $(Get-Content -LiteralPath $reportPath -Raw)"
    }

    # 5b. export --json (pure structured JSON on stdout)
    Write-Host "[smoke] Checking export --json..."
    $outJsonDir = Join-Path $tempRoot "out-json"
    $exportJsonRes = Invoke-Cli @("export", "--no-local-profiles", "--no-decompression-cache", $syntheticFixturePath, "--output", $outJsonDir, "--type", "TextAsset", "--json")
    if ($exportJsonRes.ExitCode -ne 0) { throw "export --json failed with exit code $($exportJsonRes.ExitCode). StdErr: $($exportJsonRes.StdErr)" }
    $exportJson = $exportJsonRes.StdOut | ConvertFrom-Json
    if ($exportJson.schemaVersion -ne 1 -or $exportJson.status -ne "Completed" -or $exportJson.exportedCount -ne 2) {
        throw "Unexpected export --json payload: $($exportJsonRes.StdOut)"
    }

    # 5c. batch-export --json --report
    Write-Host "[smoke] Checking batch-export --json --report..."
    $batchOutDir = Join-Path $tempRoot "out-batch"
    $batchReportPath = Join-Path $tempRoot "batch-report.json"
    $batchRes = Invoke-Cli @("batch-export", "--no-local-profiles", "--no-decompression-cache", $syntheticFixturePath, "--output", $batchOutDir, "--type", "TextAsset", "--json", "--report", $batchReportPath)
    if ($batchRes.ExitCode -ne 0) { throw "batch-export failed with exit code $($batchRes.ExitCode). StdErr: $($batchRes.StdErr)" }
    $batchJson = $batchRes.StdOut | ConvertFrom-Json
    if ($batchJson.schemaVersion -ne 1 -or $batchJson.status -ne "Completed" -or $batchJson.summary.exportedCount -ne 2) {
        throw "Unexpected batch-export --json payload: $($batchRes.StdOut)"
    }
    $batchReport = Get-Content -LiteralPath $batchReportPath -Raw | ConvertFrom-Json
    if ($batchReport.schemaVersion -ne 1 -or $batchReport.status -ne "Completed" -or $batchReport.exportedCount -ne 2) {
        throw "Unexpected batch-export report: $(Get-Content -LiteralPath $batchReportPath -Raw)"
    }

    # 5d. export-object raw --json --report
    Write-Host "[smoke] Checking export-object raw --json --report..."
    $objOutDir = Join-Path $tempRoot "out-obj"
    $objReportPath = Join-Path $tempRoot "obj-report.json"
    $objRes = Invoke-Cli @("export-object", "--no-local-profiles", "--no-decompression-cache", $syntheticFixturePath, "raw", "--file", "level0", "--path-id", "101", "--output", $objOutDir, "--json", "--report", $objReportPath)
    if ($objRes.ExitCode -ne 0) { throw "export-object failed with exit code $($objRes.ExitCode). StdErr: $($objRes.StdErr)" }
    $objJson = $objRes.StdOut | ConvertFrom-Json
    if ($objJson.schemaVersion -ne 1 -or $objJson.status -ne "Completed" -or -not (Test-Path -LiteralPath (Join-Path $objOutDir "object.bin"))) {
        throw "Unexpected export-object result: $($objRes.StdOut)"
    }

    # 6. Partial failure + stdout JSON purity + stderr diagnostic routing + exit code 3
    Write-Host "[smoke] Checking partial failure exit code (3) and stdout JSON purity..."
    $partialDir = Join-Path $tempRoot "out-partial"
    $partialReportPath = Join-Path $tempRoot "partial-report.json"
    New-Item -ItemType Directory -Force -Path (Join-Path $partialDir "TextAsset\greeting.txt") | Out-Null
    $partialRes = Invoke-Cli @("export", "--no-local-profiles", "--no-decompression-cache", $syntheticFixturePath, "--output", $partialDir, "--type", "TextAsset", "--json", "--report", $partialReportPath)
    if ($partialRes.ExitCode -ne 3) { throw "Expected exit code 3 for partial export, got $($partialRes.ExitCode). StdErr: $($partialRes.StdErr)" }
    if ([string]::IsNullOrWhiteSpace($partialRes.StdErr)) { throw "Expected failure diagnostic on stderr during partial export." }
    $partialJson = $partialRes.StdOut | ConvertFrom-Json
    if ($partialJson.schemaVersion -ne 1 -or $partialJson.status -ne "Partial" -or $partialJson.exportedCount -ne 1 -or $partialJson.failedCount -ne 1) {
        throw "Unexpected partial export JSON payload: $($partialRes.StdOut)"
    }

    # 7. Exit code contract checks (invalid args = 2, missing path = 1 + Failed JSON)
    Write-Host "[smoke] Checking exit code semantics..."
    $invalidRes = Invoke-Cli @("unknown-command")
    if ($invalidRes.ExitCode -ne 2) { throw "Expected exit code 2 for unknown command, got $($invalidRes.ExitCode)." }

    $missingRes = Invoke-Cli @("export", "--no-local-profiles", "--no-decompression-cache", (Join-Path $tempRoot "does-not-exist"), "--output", (Join-Path $tempRoot "missing-out"), "--json")
    if ($missingRes.ExitCode -ne 1) { throw "Expected exit code 1 for missing path, got $($missingRes.ExitCode)." }
    $missingJson = $missingRes.StdOut | ConvertFrom-Json
    if ($missingJson.schemaVersion -ne 1 -or $missingJson.status -ne "Failed") {
        throw "Unexpected missing-path JSON payload: $($missingRes.StdOut)"
    }

    # 8. Optional real fixture check (exercises native compressed texture decoder + export-scene GLB)
    if (-not [string]::IsNullOrWhiteSpace($FixturePath)) {
        if (-not (Test-Path -LiteralPath $FixturePath)) {
            throw "Provided -FixturePath does not exist: '$FixturePath'."
        }

        Write-Host "[smoke] Checking native compressed Texture2D decoding on fixture..."
        $texOutDir = Join-Path $tempRoot "fixture-tex"
        $texReportPath = Join-Path $tempRoot "fixture-tex-report.json"
        $texRes = Invoke-Cli @("export", "--no-local-profiles", "--no-decompression-cache", $FixturePath, "--output", $texOutDir, "--type", "Texture2D", "--filter", "tex_dxt1", "--image-format", "png", "--json", "--report", $texReportPath)
        if ($texRes.ExitCode -ne 0) { throw "Fixture Texture2D export failed with exit code $($texRes.ExitCode). StdErr: $($texRes.StdErr)" }
        $texJson = $texRes.StdOut | ConvertFrom-Json
        if ($texJson.schemaVersion -ne 1 -or $texJson.status -ne "Completed" -or $texJson.exportedCount -lt 1) {
            throw "Unexpected fixture texture JSON: $($texRes.StdOut)"
        }
        $pngFile = Join-Path $texOutDir "Texture2D\tex_dxt1.png"
        if (-not (Test-Path -LiteralPath $pngFile)) { throw "Decoded DXT1 PNG missing: $pngFile" }
        $pngBytes = [System.IO.File]::ReadAllBytes($pngFile)
        if ($pngBytes.Length -lt 8 -or $pngBytes[0] -ne 0x89 -or $pngBytes[1] -ne 0x50 -or $pngBytes[2] -ne 0x4E -or $pngBytes[3] -ne 0x47) {
            throw "Decoded DXT1 output is not a valid PNG file: $pngFile"
        }

        Write-Host "[smoke] Checking export-scene --mode glb on fixture..."
        $sceneOutFile = Join-Path $tempRoot "fixture-scene\scene.glb"
        $sceneReportPath = Join-Path $tempRoot "fixture-scene-report.json"
        $sceneRes = Invoke-Cli @("export-scene", "--no-local-profiles", "--no-decompression-cache", $FixturePath, "--mode", "glb", "--output", $sceneOutFile, "--json", "--report", $sceneReportPath)
        if ($sceneRes.ExitCode -ne 0) { throw "Fixture export-scene failed with exit code $($sceneRes.ExitCode). StdErr: $($sceneRes.StdErr)" }
        $sceneJson = $sceneRes.StdOut | ConvertFrom-Json
        if ($sceneJson.schemaVersion -ne 1 -or $sceneJson.status -ne "Completed") {
            throw "Unexpected fixture export-scene JSON: $($sceneRes.StdOut)"
        }
        if (-not (Test-Path -LiteralPath $sceneOutFile)) { throw "Expected scene GLB missing: $sceneOutFile" }
        $glbHeader = [System.Text.Encoding]::ASCII.GetString([System.IO.File]::ReadAllBytes($sceneOutFile), 0, 4)
        if ($glbHeader -ne "glTF") { throw "Exported scene GLB magic mismatch: '$glbHeader'." }

        Write-Host "[smoke] Checking ComputeShader list and compute inspect on fixture..."
        $csListRes = Invoke-Cli @("list", "--no-local-profiles", "--no-decompression-cache", $FixturePath, "--type", "ComputeShader", "--json")
        if ($csListRes.ExitCode -ne 0) {
            throw "Fixture list --type ComputeShader failed with exit code $($csListRes.ExitCode). StdErr: $($csListRes.StdErr)"
        }
        $csListJson = $csListRes.StdOut | ConvertFrom-Json
        if ($csListJson.schemaVersion -ne 1) {
            throw "Unexpected list --type ComputeShader JSON: $($csListRes.StdOut)"
        }
        if ($csListJson.count -gt 0) {
            $computeRes = Invoke-Cli @("compute", "inspect", "--no-local-profiles", "--no-decompression-cache", $FixturePath, "--format", "json")
            if ($computeRes.ExitCode -ne 0 -or [string]::IsNullOrWhiteSpace($computeRes.StdOut)) {
                throw "Fixture compute inspect failed with exit code $($computeRes.ExitCode). StdErr: $($computeRes.StdErr)"
            }
            $computeJson = $computeRes.StdOut | ConvertFrom-Json
            if ($computeJson.schemaVersion -ne 1 -or $computeJson.command -ne "compute inspect" -or $computeJson.count -lt 1 -or $computeJson.failedCount -ne 0) {
                throw "Unexpected fixture compute inspect JSON: $($computeRes.StdOut)"
            }
            $firstCs = $computeJson.computeShaders[0]
            if (-not $firstCs.success -or $firstCs.trailingBytes -ne 0 -or $firstCs.variants.Count -lt 1) {
                throw "ComputeShader inspection reported invalid result for '$($firstCs.name)' (success=$($firstCs.success), trailingBytes=$($firstCs.trailingBytes), variants=$($firstCs.variants.Count))."
            }
            Write-Host "[smoke] Verified compute inspect for '$($firstCs.name)' ($($firstCs.variantCount) variants, $($firstCs.kernelCount) kernels, 0 trailing bytes)."
        }
    }

    Write-Host "[smoke] All AssetStudio.CLI smoke checks passed!"
}
finally {
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
