param(
    [string]$DownloadDirectory = $env:RUNNER_TEMP,
    [string]$DriverDirectory = (Join-Path $DownloadDirectory 'test-graphics')
)

$ErrorActionPreference = 'Stop'
$DownloadDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($DownloadDirectory)
$DriverDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($DriverDirectory)

function Get-VerifiedArchive([string]$Uri, [string]$Digest) {
    $archive = Join-Path $DownloadDirectory ([IO.Path]::GetFileName($Uri))
    if (-not (Test-Path -LiteralPath $archive)) {
        Invoke-WebRequest -UseBasicParsing -Uri $Uri -OutFile $archive
    }
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $archive).Hash -ne $Digest) {
        throw "Invalid SHA256 for $archive"
    }
    return $archive
}

$mesa = Get-VerifiedArchive 'https://github.com/pal1000/mesa-dist-win/releases/download/26.3.3/mesa3d-26.3.3-release-msvc.7z' '13e1eac06eae95235d9fc539479e76249aae620073db2a9f3724c25a4d92f48c'
$runtime = Get-VerifiedArchive 'https://sdk.lunarg.com/sdk/download/1.4.370.0/windows/VulkanRT-X64-1.4.370.0-Components.zip' 'c6da9e9a9cd77302e93fa4d1c5e1bbe7587abad80108d5dbebebe0d9ee9dd82f'

# These modules belong only to the test process. Keep them outside the publish trees.
New-Item -ItemType Directory -Path $DriverDirectory -Force | Out-Null
$sevenZip = Join-Path $env:ProgramFiles '7-Zip\7z.exe'
& $sevenZip e -y "-o$DriverDirectory" $mesa 'x64\vulkan_lvp.dll' 'x64\lvp_icd.x86_64.json' 'x64\opengl32.dll' 'x64\libgallium_wgl.dll'
if ($LASTEXITCODE) { throw "Failed to unpack Mesa" }
& $sevenZip e -y "-o$DriverDirectory" $runtime 'VulkanRT-X64-1.4.370.0-Components\x64\vulkan-1.dll' 'VulkanRT-X64-1.4.370.0-Components\x64\vulkaninfo.exe'
if ($LASTEXITCODE) { throw "Failed to unpack the Vulkan loader" }

$icdPath = [IO.Path]::GetFullPath((Join-Path $DriverDirectory 'lvp_icd.x86_64.json'))
$isElevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator
)
if ($isElevated) {
    # The Vulkan loader ignores VK_DRIVER_FILES in elevated processes, so register the manifest under HKLM.
    [Microsoft.Win32.Registry]::SetValue(
        'HKEY_LOCAL_MACHINE\SOFTWARE\Khronos\Vulkan\Drivers',
        $icdPath,
        0,
        [Microsoft.Win32.RegistryValueKind]::DWord
    )
}

$env:VK_DRIVER_FILES = $icdPath
$env:LP_NUM_THREADS = '2'
$summary = & (Join-Path $DriverDirectory 'vulkaninfo.exe') --summary
$summary
if ($LASTEXITCODE -or -not ($summary -match 'llvmpipe')) {
    throw 'The test host did not enumerate lavapipe.'
}
@(
    "ASSETSTUDIO_TEST_GRAPHICS_DIR=$DriverDirectory"
    "VK_DRIVER_FILES=$icdPath"
    "LP_NUM_THREADS=$env:LP_NUM_THREADS"
    'GALLIUM_DRIVER=llvmpipe'
    'ASSETSTUDIO_TEST_SOFTWARE=1'
    'ASSETSTUDIO_TEST_OODLE=unavailable'
) | Out-File -FilePath $env:GITHUB_ENV -Encoding utf8 -Append
