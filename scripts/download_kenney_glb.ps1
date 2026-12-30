[CmdletBinding()]
param(
    [string]$Destination = (Join-Path (Split-Path -Parent $PSScriptRoot) "RimClone.Engine/Assets/Models")
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

# Windows PowerShell 5.1 may otherwise require the retired Internet Explorer parser.
# GitHub's raw endpoints require TLS 1.2 on older .NET Framework installations.
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$Revision = "3694c6879e487c108f55677be7dd2ca75b07cc3b"
$BaseUrl = "https://raw.githubusercontent.com/shorepine/kenney/$Revision"
$Destination = [IO.Path]::GetFullPath($Destination)

$Assets = @(
    "3d/blocky-characters/character-a.glb",
    "3d/blocky-characters/Textures/texture-a.png",
    "3d/mini-characters/character-male-a.glb",
    "3d/mini-characters/Textures/colormap.png",
    "3d/space/craft_racer.glb",
    "3d/space/craft_cargoA.glb",
    "3d/space/turret_single.glb",
    "3d/space/turret_double.glb",
    "3d/space/hangar_smallA.glb",
    "3d/space/hangar_largeA.glb",
    "3d/space/rocket_baseA.glb",
    "3d/space/machine_generator.glb",
    "3d/space/structure.glb",
    "3d/space-station/structure.glb",
    "3d/space-station/container.glb",
    "3d/space-station/Textures/colormap.png"
)

function Test-KenneyAsset {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$RelativePath
    )

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        return $false
    }

    $extension = [IO.Path]::GetExtension($RelativePath).ToLowerInvariant()
    if ($extension -eq ".glb") {
        $signature = [byte[]](0x67, 0x6C, 0x54, 0x46)
        $minimumLength = 12
    }
    elseif ($extension -eq ".png") {
        $signature = [byte[]](137, 80, 78, 71, 13, 10, 26, 10)
        $minimumLength = 8
    }
    else {
        return ((Get-Item -LiteralPath $Path).Length -gt 0)
    }

    if ((Get-Item -LiteralPath $Path).Length -lt $minimumLength) {
        return $false
    }

    $stream = $null
    try {
        $stream = [IO.File]::OpenRead($Path)
        $buffer = [byte[]]::new($signature.Length)
        $read = $stream.Read($buffer, 0, $buffer.Length)
        if ($read -ne $signature.Length) {
            return $false
        }

        for ($i = 0; $i -lt $signature.Length; $i++) {
            if ($buffer[$i] -ne $signature[$i]) {
                return $false
            }
        }

        return $true
    }
    catch {
        return $false
    }
    finally {
        if ($null -ne $stream) {
            $stream.Dispose()
        }
    }
}

New-Item -ItemType Directory -Force -Path $Destination | Out-Null

# Keep the completion marker in obj, not in the source asset directory.
$ProjectDirectory = Split-Path -Parent (Split-Path -Parent $Destination)
$MarkerDirectory = Join-Path $ProjectDirectory "obj"
New-Item -ItemType Directory -Force -Path $MarkerDirectory | Out-Null
$ReadyMarker = Join-Path $MarkerDirectory "kenney-assets.ready"
if (Test-Path -LiteralPath $ReadyMarker) {
    Remove-Item -LiteralPath $ReadyMarker -Force
}

$Downloaded = 0
$Kept = 0

foreach ($Asset in $Assets) {
    $Relative = $Asset.Substring(3)
    $Target = Join-Path $Destination ($Relative.Replace('/', [IO.Path]::DirectorySeparatorChar))
    $Parent = Split-Path -Parent $Target
    New-Item -ItemType Directory -Force -Path $Parent | Out-Null

    if (Test-KenneyAsset -Path $Target -RelativePath $Relative) {
        Write-Host "KEEP  $Relative"
        $Kept++
        continue
    }

    if (Test-Path -LiteralPath $Target) {
        Remove-Item -LiteralPath $Target -Force
        Write-Host "REPAIR $Relative"
    }

    $Uri = "$BaseUrl/$Asset"
    $Temporary = "$Target.download"
    if (Test-Path -LiteralPath $Temporary) {
        Remove-Item -LiteralPath $Temporary -Force
    }

    Write-Host "GET   $Uri"
    try {
        Invoke-WebRequest -UseBasicParsing -Uri $Uri -OutFile $Temporary -TimeoutSec 90 -ErrorAction Stop

        if (-not (Test-KenneyAsset -Path $Temporary -RelativePath $Relative)) {
            throw "Downloaded file has an invalid or incomplete signature."
        }

        Move-Item -LiteralPath $Temporary -Destination $Target -Force
        $Downloaded++
    }
    catch {
        if (Test-Path -LiteralPath $Temporary) {
            Remove-Item -LiteralPath $Temporary -Force
        }

        throw "Failed to download '$Relative' from '$Uri': $($_.Exception.Message)"
    }
}

# The marker is written only after every asset has been verified.
Set-Content -LiteralPath $ReadyMarker -Value "revision=$Revision`ndownloaded=$Downloaded`nkept=$Kept" -Encoding ASCII
Write-Host "Kenney GLB assets ready: downloaded=$Downloaded kept=$Kept total=$($Assets.Count) destination=$Destination revision=$Revision"
