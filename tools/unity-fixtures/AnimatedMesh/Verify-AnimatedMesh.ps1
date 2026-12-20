# Reproduce the real Unity -> AssetStudio -> Blender -> AssetStudio -> Unity roundtrip.
# Use an external 6000.5.10f1 project containing AnimatedMeshProof.cs under Assets/Editor.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Project,
    [Parameter(Mandatory)][string]$Unity,
    [Parameter(Mandatory)][string]$Blender,
    [Parameter(Mandatory)][string]$Cli,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath "$PSScriptRoot\..\..\..").ProviderPath
$Project = (Resolve-Path -LiteralPath $Project).ProviderPath
$Output = [IO.Path]::GetFullPath($Output)
foreach ($path in @($Project, $Output)) {
    if ($path -eq $repo -or $path.StartsWith("$repo\", [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Both the Unity project and the run directory must be outside the repository.'
    }
}
if (Test-Path -LiteralPath $Output) { throw 'Choose a new run directory for each proof.' }
if ((Get-FileHash -LiteralPath "$PSScriptRoot\AnimatedMeshProof.cs").Hash -ne
    (Get-FileHash -LiteralPath "$Project\Assets\Editor\AnimatedMeshProof.cs").Hash) {
    throw 'The Unity project must contain this version of AnimatedMeshProof.cs.'
}
New-Item -ItemType Directory -Path $Output | Out-Null
$source = "$repo\AssetStudio.Tests\Fixtures\Unity\6000.5\animated-mesh\sail.bundle"
$cab = 'CAB-94f47fd851c19a990bcf3081af025112'
& $Cli export-scene $source --mode glb --scene-name Scene --root $cab 5147200314893696905 --clip $cab 6112422756689805727 --output "$Output\sail.glb" --no-manifest
if ($LASTEXITCODE -ne 0) { throw 'Scene export failed.' }
$blenderArgs = '--background --factory-startup --python-exit-code 1 --python "{0}" -- "{1}\sail.glb" "{1}"' -f "$repo\tools\blender-fixtures\animated_mesh.py", $Output
$process = Start-Process -WindowStyle Hidden -FilePath $Blender -ArgumentList $blenderArgs -PassThru -RedirectStandardOutput "$Output\blender.log" -RedirectStandardError "$Output\blender.err"
# Windows PowerShell must retain the process handle until the exit code is read.
$null = $process.Handle
if (!$process.WaitForExit(300000)) { $process.Kill(); throw 'Blender timed out.' }
$process.WaitForExit()
if ($process.ExitCode -ne 0 -or !(Select-String -LiteralPath "$Output\blender.log" -Pattern '^BLENDER_PASS .*triangles 1400 bones 2' -Quiet)) {
    throw "Blender verification failed (exit $($process.ExitCode))."
}
& $Cli edit-mesh $source 1642208843005249392 "$Output\sail-edited.glb" "$Output\edited" --entry $cab --inline --compression lz4
if ($LASTEXITCODE -ne 0) { throw 'Edited bundle failed AssetStudio verification.' }
$unityArgs = '-batchmode -quit -projectPath "{0}" -executeMethod AnimatedMeshProof.Verify -logFile "{1}\Verify.log" -editedBundle "{1}\edited\sail.bundle" -samples "{1}\samples.txt" -proofDir "{1}"' -f $Project, $Output
$process = Start-Process -WindowStyle Hidden -FilePath $Unity -ArgumentList $unityArgs -PassThru
$null = $process.Handle
if (!$process.WaitForExit(300000)) { $process.Kill(); throw 'Unity timed out.' }
$process.WaitForExit()
if ($process.ExitCode -ne 0 -or !(Select-String -LiteralPath "$Output\Verify.log" -Pattern '^SAIL_PASS Unity=6000\.5\.10f1 triangles=1400 ' -Quiet)) {
    throw "Unity verification failed (exit $($process.ExitCode))."
}
foreach ($tool in 'unity','blender') {
    if ((Get-FileHash -LiteralPath "$Output\$tool-0.png").Hash -eq (Get-FileHash -LiteralPath "$Output\$tool-12.png").Hash) {
        throw "$tool rendered the same pixels at both poses."
    }
}
Select-String -LiteralPath "$Output\Verify.log" -Pattern '^SAIL_(PASS|SAMPLE|RENDER)' | ForEach-Object { $_.Line }
