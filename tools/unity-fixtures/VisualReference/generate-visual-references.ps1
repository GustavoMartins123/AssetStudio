[CmdletBinding()]
param(
    [string]$UnityEditorsRoot = "",
    [string[]]$Versions = @("2022.3.62f3", "6000.0.85f2"),
    [string[]]$Targets = @(),
    [int]$Width = 640,
    [int]$Height = 360,
    [int]$Msaa = 0,
    [string]$WorkDir = "",
    [string]$OutDir = ""
)

$ErrorActionPreference = "Stop"

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = (Resolve-Path -LiteralPath (Join-Path $ScriptDir "..\..\..")).ProviderPath
$GeneratorScript = Join-Path $ScriptDir "Editor\BuildVisualReferenceScene.cs"

if (-not (Test-Path -LiteralPath $GeneratorScript)) {
    throw "Generator script not found: $GeneratorScript"
}

if ([string]::IsNullOrWhiteSpace($WorkDir)) {
    $WorkDir = Join-Path ([System.IO.Path]::GetTempPath()) "assetstudio-visual-references"
}
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $RepoRoot "AssetStudio.Tests\Fixtures\VisualReference"
}

$WorkDir = [System.IO.Path]::GetFullPath($WorkDir)
$OutDir = [System.IO.Path]::GetFullPath($OutDir)
$LogsDir = Join-Path $WorkDir "logs"
$ProjectsDir = Join-Path $WorkDir "projects"
New-Item -ItemType Directory -Force -Path $WorkDir, $OutDir, $LogsDir, $ProjectsDir | Out-Null

function Get-DiscoveryRoots {
    $roots = New-Object System.Collections.Generic.List[string]
    if (-not [string]::IsNullOrWhiteSpace($UnityEditorsRoot)) { $roots.Add($UnityEditorsRoot) }
    if (-not [string]::IsNullOrWhiteSpace($env:UNITY_EDITORS)) { $roots.Add($env:UNITY_EDITORS) }
    if (-not [string]::IsNullOrWhiteSpace($env:UNITY_HUB_EDITOR_ROOT)) { $roots.Add($env:UNITY_HUB_EDITOR_ROOT) }

    if (-not [string]::IsNullOrWhiteSpace($env:APPDATA)) {
        $secondaryPathFile = Join-Path $env:APPDATA "UnityHub\secondaryInstallPath.json"
        if (Test-Path -LiteralPath $secondaryPathFile) {
            try {
                $raw = (Get-Content -LiteralPath $secondaryPathFile -Raw).Trim()
                if (-not [string]::IsNullOrWhiteSpace($raw)) {
                    $parsed = $raw | ConvertFrom-Json
                    if ($parsed -is [string] -and -not [string]::IsNullOrWhiteSpace($parsed)) {
                        $roots.Add($parsed)
                    }
                    elseif ($null -ne $parsed.path -and -not [string]::IsNullOrWhiteSpace([string]$parsed.path)) {
                        $roots.Add([string]$parsed.path)
                    }
                }
            }
            catch {
                if (-not [string]::IsNullOrWhiteSpace($raw)) {
                    $trimmed = $raw.Trim('"')
                    if (-not [string]::IsNullOrWhiteSpace($trimmed)) {
                        $roots.Add($trimmed)
                    }
                }
            }
        }
    }

    return $roots
}

function Get-InstalledUnityEditors {
    $candidates = New-Object System.Collections.Generic.List[object]
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

    foreach ($root in (Get-DiscoveryRoots)) {
        if (-not (Test-Path -LiteralPath $root)) { continue }
        foreach ($dir in (Get-ChildItem -LiteralPath $root -Directory -ErrorAction SilentlyContinue)) {
            $exe = Join-Path $dir.FullName "Editor\Unity.exe"
            if (-not (Test-Path -LiteralPath $exe)) {
                $exe = Join-Path $dir.FullName "Editor\Unity"
            }
            if ((Test-Path -LiteralPath $exe) -and $seen.Add($exe)) {
                $candidates.Add([PSCustomObject]@{ Version = $dir.Name; Path = $exe })
            }
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($env:APPDATA)) {
        $hubV2 = Join-Path $env:APPDATA "UnityHub\editors-v2.json"
        if (Test-Path -LiteralPath $hubV2) {
            try {
                $parsed = Get-Content -LiteralPath $hubV2 -Raw | ConvertFrom-Json
                if ($null -ne $parsed.data) {
                    foreach ($item in $parsed.data) {
                        $loc = $item.location
                        if ($loc -is [array] -and $loc.Count -gt 0) { $loc = $loc[0] }
                        if ([string]::IsNullOrWhiteSpace($loc)) { continue }
                        $exe = [string]$loc
                        if (Test-Path -LiteralPath $exe -PathType Container) {
                            $probe = Join-Path $exe "Editor\Unity.exe"
                            if (-not (Test-Path -LiteralPath $probe)) { $probe = Join-Path $exe "Editor\Unity" }
                            $exe = $probe
                        }
                        if ((Test-Path -LiteralPath $exe -PathType Leaf) -and $seen.Add($exe)) {
                            $candidates.Add([PSCustomObject]@{ Version = [string]$item.version; Path = $exe })
                        }
                    }
                }
            }
            catch {
            }
        }
    }

    return $candidates
}

function Resolve-UnityEditor {
    param(
        [string]$Version,
        [object[]]$Editors
    )

    if ($Editors.Count -eq 0) { return $null }
    $exact = $Editors | Where-Object { $_.Version -eq $Version } | Select-Object -First 1
    if ($null -ne $exact) { return $exact.Path }
    return $null
}

function Normalize-PipelineName {
    param([string]$Pipeline)
    switch ($Pipeline.ToLowerInvariant()) {
        "builtin" { return "BuiltIn" }
        "built-in" { return "BuiltIn" }
        "urp" { return "Urp" }
        "hdrp" { return "Hdrp" }
        default { throw "Unsupported pipeline '$Pipeline'. Expected BuiltIn, Urp, or Hdrp." }
    }
}

function Normalize-ColorSpaceName {
    param([string]$ColorSpace)
    switch ($ColorSpace.ToLowerInvariant()) {
        "linear" { return "Linear" }
        "gamma" { return "Gamma" }
        default { throw "Unsupported color space '$ColorSpace'. Expected Linear or Gamma." }
    }
}

function Resolve-BundledPackageVersion {
    param(
        [string]$EditorExe,
        [string]$PackageName
    )

    $editorDir = Split-Path -Parent $EditorExe
    $pmRoot = Join-Path $editorDir "Data\Resources\PackageManager"

    $builtInPkgJson = Join-Path $pmRoot "BuiltInPackages\$PackageName\package.json"
    if (Test-Path -LiteralPath $builtInPkgJson) {
        try {
            $pkg = Get-Content -LiteralPath $builtInPkgJson -Raw | ConvertFrom-Json
            if (-not [string]::IsNullOrWhiteSpace([string]$pkg.version)) {
                return [string]$pkg.version
            }
        }
        catch {
        }
    }

    $editorManifest = Join-Path $pmRoot "Editor\manifest.json"
    if (Test-Path -LiteralPath $editorManifest) {
        try {
            $manifest = Get-Content -LiteralPath $editorManifest -Raw | ConvertFrom-Json
            if ($null -ne $manifest.packages) {
                $prop = $manifest.packages.PSObject.Properties[$PackageName]
                if ($null -ne $prop -and $null -ne $prop.Value -and -not [string]::IsNullOrWhiteSpace([string]$prop.Value.version)) {
                    return [string]$prop.Value.version
                }
            }
            if ($null -ne $manifest.dependencies) {
                $depProp = $manifest.dependencies.PSObject.Properties[$PackageName]
                if ($null -ne $depProp -and -not [string]::IsNullOrWhiteSpace([string]$depProp.Value)) {
                    return [string]$depProp.Value
                }
            }
        }
        catch {
        }
    }

    $templatesDir = Join-Path $pmRoot "ProjectTemplates"
    if ((Test-Path -LiteralPath $templatesDir) -and ($null -ne (Get-Command tar.exe -ErrorAction SilentlyContinue))) {
        foreach ($tgz in (Get-ChildItem -LiteralPath $templatesDir -Filter "*.tgz" -ErrorAction SilentlyContinue)) {
            try {
                $entryText = & tar.exe -xOzf $tgz.FullName "package/ProjectData~/Packages/manifest.json" 2>$null
                if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace(($entryText -join "`n"))) {
                    $tplManifest = ($entryText -join "`n") | ConvertFrom-Json
                    if ($null -ne $tplManifest.dependencies) {
                        $tplProp = $tplManifest.dependencies.PSObject.Properties[$PackageName]
                        if ($null -ne $tplProp -and -not [string]::IsNullOrWhiteSpace([string]$tplProp.Value)) {
                            return [string]$tplProp.Value
                        }
                    }
                }
            }
            catch {
            }
        }
    }

    return $null
}

function Write-ProjectManifest {
    param(
        [string]$ProjectDir,
        [string]$EditorExe,
        [string]$Pipeline
    )

    $packagesDir = Join-Path $ProjectDir "Packages"
    New-Item -ItemType Directory -Force -Path $packagesDir | Out-Null

    $dependencies = [ordered]@{
        "com.unity.modules.animation" = "1.0.0"
        "com.unity.modules.imageconversion" = "1.0.0"
        "com.unity.modules.jsonserialize" = "1.0.0"
        "com.unity.modules.particlesystem" = "1.0.0"
        "com.unity.modules.terrain" = "1.0.0"
        "com.unity.modules.terrainphysics" = "1.0.0"
        "com.unity.modules.ui" = "1.0.0"
        "com.unity.modules.uielements" = "1.0.0"
    }

    $uguiVer = Resolve-BundledPackageVersion -EditorExe $EditorExe -PackageName "com.unity.ugui"
    if ([string]::IsNullOrWhiteSpace($uguiVer)) {
        $uguiVer = "1.0.0"
    }
    $dependencies["com.unity.ugui"] = $uguiVer

    if ($Pipeline -eq "Urp") {
        $urpVer = Resolve-BundledPackageVersion -EditorExe $EditorExe -PackageName "com.unity.render-pipelines.universal"
        if ([string]::IsNullOrWhiteSpace($urpVer)) {
            throw "Could not determine bundled com.unity.render-pipelines.universal version from Unity installation: $EditorExe"
        }
        $dependencies["com.unity.render-pipelines.universal"] = $urpVer
    }
    elseif ($Pipeline -eq "Hdrp") {
        $hdrpVer = Resolve-BundledPackageVersion -EditorExe $EditorExe -PackageName "com.unity.render-pipelines.high-definition"
        if ([string]::IsNullOrWhiteSpace($hdrpVer)) {
            throw "Could not determine bundled com.unity.render-pipelines.high-definition version from Unity installation: $EditorExe"
        }
        $dependencies["com.unity.render-pipelines.high-definition"] = $hdrpVer
    }

    $manifestObj = [ordered]@{
        dependencies = $dependencies
    }
    $manifestPath = Join-Path $packagesDir "manifest.json"
    $manifestJson = $manifestObj | ConvertTo-Json -Depth 6
    [System.IO.File]::WriteAllText($manifestPath, $manifestJson, (New-Object System.Text.UTF8Encoding($false)))
}

function Get-FileSha256Lower {
    param([string]$FilePath)
    return (Get-FileHash -LiteralPath $FilePath -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Parse-TargetSpecs {
    $specs = New-Object System.Collections.Generic.List[object]
    if ($Targets.Count -gt 0) {
        foreach ($raw in $Targets) {
            $parts = $raw.Split(':')
            if ($parts.Count -lt 2 -or $parts.Count -gt 3) {
                throw "Invalid -Targets entry '$raw'. Expected Version:Pipeline[:ColorSpace]."
            }
            $ver = $parts[0].Trim()
            $pipe = Normalize-PipelineName -Pipeline $parts[1].Trim()
            $cs = if ($parts.Count -eq 3 -and -not [string]::IsNullOrWhiteSpace($parts[2])) {
                Normalize-ColorSpaceName -ColorSpace $parts[2].Trim()
            }
            else {
                "Linear"
            }
            $specs.Add([PSCustomObject]@{ Version = $ver; Pipeline = $pipe; ColorSpace = $cs })
        }
    }
    else {
        foreach ($ver in $Versions) {
            $specs.Add([PSCustomObject]@{ Version = $ver.Trim(); Pipeline = "BuiltIn"; ColorSpace = "Linear" })
        }
    }
    return $specs
}

$installedEditors = @(Get-InstalledUnityEditors)
$targetSpecs = Parse-TargetSpecs
if ($targetSpecs.Count -eq 0) {
    throw "No generation targets specified."
}

$manifestEntries = New-Object System.Collections.Generic.List[object]

foreach ($spec in $targetSpecs) {
    $editorExe = Resolve-UnityEditor -Version $spec.Version -Editors $installedEditors
    if ([string]::IsNullOrWhiteSpace($editorExe)) {
        $available = ($installedEditors | ForEach-Object { "$($_.Version) ($($_.Path))" }) -join ", "
        throw "Unity Editor $($spec.Version) was not found. Discovered editors: [$available]"
    }

    $id = "$($spec.Version)-$($spec.Pipeline)-$($spec.ColorSpace)"
    $projectDir = Join-Path $ProjectsDir $id
    $stageOutDir = Join-Path $WorkDir "out\$id"
    $finalOutDir = Join-Path $OutDir $id
    $logFile = Join-Path $LogsDir "$id.log"

    if (Test-Path -LiteralPath $stageOutDir) {
        Remove-Item -LiteralPath $stageOutDir -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $stageOutDir | Out-Null
    New-Item -ItemType Directory -Force -Path (Join-Path $projectDir "Assets\Editor") | Out-Null
    New-Item -ItemType Directory -Force -Path (Join-Path $projectDir "ProjectSettings") | Out-Null

    Write-ProjectManifest -ProjectDir $projectDir -EditorExe $editorExe -Pipeline $spec.Pipeline
    Copy-Item -LiteralPath $GeneratorScript -Destination (Join-Path $projectDir "Assets\Editor\BuildVisualReferenceScene.cs") -Force

    $unityArgs = @(
        "-batchmode",
        "-quit",
        "-projectPath", "`"$projectDir`"",
        "-buildTarget", "StandaloneWindows64",
        "-executeMethod", "BuildVisualReferenceScene.Run",
        "-outDir", "`"$stageOutDir`"",
        "-pipeline", $spec.Pipeline,
        "-colorSpace", $spec.ColorSpace,
        "-width", $Width.ToString(),
        "-height", $Height.ToString(),
        "-msaa", $Msaa.ToString(),
        "-logFile", "`"$logFile`""
    ) -join " "

    Write-Host "Running Unity $($spec.Version) [$($spec.Pipeline) / $($spec.ColorSpace)] -> $id"
    $proc = Start-Process -FilePath $editorExe -ArgumentList $unityArgs -WindowStyle Hidden -PassThru
    $null = $proc.Handle
    try {
        $proc.PriorityClass = [System.Diagnostics.ProcessPriorityClass]::BelowNormal
    }
    catch {
    }
    $proc.WaitForExit()

    if ($proc.ExitCode -ne 0) {
        throw "Unity exited with code $($proc.ExitCode) for $id. Log: $logFile"
    }
    if (-not (Test-Path -LiteralPath $logFile)) {
        throw "Unity log file missing for ${id}: $logFile"
    }

    $logContent = Get-Content -LiteralPath $logFile -Raw
    if ($logContent -match 'error CS\d+:' -or
        $logContent -match 'Scripts have compiler errors' -or
        $logContent -match 'VISUAL_REFERENCE_ERROR') {
        throw "Unity editor log reported compiler or runtime errors for $id. Log: $logFile"
    }
    if ($logContent -notmatch 'VISUAL_REFERENCE_DONE') {
        throw "Unity editor log did not emit VISUAL_REFERENCE_DONE for $id. Log: $logFile"
    }

    $bundleSrc = Join-Path $stageOutDir "visual_reference_scene.bundle"
    if (-not (Test-Path -LiteralPath $bundleSrc)) {
        throw "Missing generated AssetBundle for ${id}: $bundleSrc"
    }

    $metaFiles = @(Get-ChildItem -LiteralPath $stageOutDir -Filter "*.metadata.json" -File | Sort-Object Name)
    if ($metaFiles.Count -eq 0) {
        throw "No metadata JSON files generated for $id in $stageOutDir"
    }

    if (Test-Path -LiteralPath $finalOutDir) {
        Remove-Item -LiteralPath $finalOutDir -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $finalOutDir | Out-Null

    $bundleDst = Join-Path $finalOutDir "visual_reference_scene.bundle"
    Copy-Item -LiteralPath $bundleSrc -Destination $bundleDst -Force
    $bundleSha = Get-FileSha256Lower -FilePath $bundleDst

    foreach ($metaFile in $metaFiles) {
        $metaDst = Join-Path $finalOutDir $metaFile.Name
        Copy-Item -LiteralPath $metaFile.FullName -Destination $metaDst -Force
        $meta = Get-Content -LiteralPath $metaDst -Raw | ConvertFrom-Json

        if ($meta.bundleSha256 -ne $bundleSha) {
            throw "Bundle SHA-256 mismatch in $($metaFile.Name) for $id."
        }

        $pngSrc = Join-Path $stageOutDir $meta.referenceImagePath
        if (-not (Test-Path -LiteralPath $pngSrc)) {
            throw "Missing referenced PNG '$($meta.referenceImagePath)' for $id."
        }
        $pngDst = Join-Path $finalOutDir $meta.referenceImagePath
        Copy-Item -LiteralPath $pngSrc -Destination $pngDst -Force

        $pngSha = Get-FileSha256Lower -FilePath $pngDst
        if ($meta.referenceImageSha256 -ne $pngSha) {
            throw "Image SHA-256 mismatch for $($meta.referenceImagePath) in $id."
        }

        $sourceKind = if (-not [string]::IsNullOrWhiteSpace([string]$meta.sourceKind)) {
            [string]$meta.sourceKind
        }
        else {
            "RealUnityEditor"
        }

        $manifestEntries.Add([ordered]@{
            referenceId = [string]$meta.referenceId
            sourceKind = $sourceKind
            sceneName = [string]$meta.sceneName
            viewName = [string]$meta.viewName
            metadataPath = "$id/$($metaFile.Name)"
            metadataSha256 = Get-FileSha256Lower -FilePath $metaDst
            imagePath = "$id/$($meta.referenceImagePath)"
            imageSha256 = $pngSha
            bundlePath = "$id/visual_reference_scene.bundle"
            bundleSha256 = $bundleSha
        })
    }
}

$manifest = [ordered]@{
    schemaVersion = "1"
    updatedUtc = [DateTime]::UtcNow.ToString("O", [System.Globalization.CultureInfo]::InvariantCulture)
    entries = @($manifestEntries.ToArray())
}

$manifestPath = Join-Path $OutDir "manifest.json"
$manifestJson = $manifest | ConvertTo-Json -Depth 10
[System.IO.File]::WriteAllText($manifestPath, $manifestJson, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "Generated $($manifestEntries.Count) visual reference entry(ies). Manifest: $manifestPath"
