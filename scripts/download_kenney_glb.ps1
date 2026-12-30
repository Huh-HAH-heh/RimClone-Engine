[CmdletBinding()]
param(
    [string]$Destination = (Join-Path (Split-Path -Parent $PSScriptRoot) "RimClone.Engine/Assets/Models")
)

$ErrorActionPreference = "Stop"
$Revision = "3694c6879e487c108f55677be7dd2ca75b07cc3b"
$BaseUrl = "https://raw.githubusercontent.com/shorepine/kenney/$Revision"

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

New-Item -ItemType Directory -Force -Path $Destination | Out-Null
$Downloaded = 0
foreach ($Asset in $Assets) {
    $Relative = $Asset.Substring(3)
    $Target = Join-Path $Destination ($Relative.Replace('/', [IO.Path]::DirectorySeparatorChar))
    $Parent = Split-Path -Parent $Target
    New-Item -ItemType Directory -Force -Path $Parent | Out-Null

    if (Test-Path -LiteralPath $Target) {
        Write-Host "KEEP  $Relative"
        continue
    }

    $Uri = "$BaseUrl/$Asset"
    Write-Host "GET   $Uri"
    Invoke-WebRequest -Uri $Uri -OutFile $Target
    if (-not (Test-Path -LiteralPath $Target) -or (Get-Item -LiteralPath $Target).Length -eq 0) {
        throw "Kenney download was empty: $Uri"
    }
    $Downloaded++
}

Write-Host "Kenney GLB assets ready: downloaded=$Downloaded destination=$Destination revision=$Revision"
