[CmdletBinding()]
param(
    [string]$Destination = ""
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$Revision = "3694c6879e487c108f55677be7dd2ca75b07cc3b"
$BaseUrl = "https://raw.githubusercontent.com/shorepine/kenney/$Revision"
$ProjectDirectory = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../RimClone.Engine"))
if ([string]::IsNullOrWhiteSpace($Destination)) {
    $Destination = Join-Path $ProjectDirectory "Assets/Models"
}
$Destination = [IO.Path]::GetFullPath($Destination)

$LogDirectory = Join-Path $ProjectDirectory "obj"
New-Item -ItemType Directory -Force -Path $LogDirectory | Out-Null
$LogFile = Join-Path $LogDirectory "kenney-assets-download.log"
$ReadyMarker = Join-Path $LogDirectory "kenney-assets.ready"
if (Test-Path -LiteralPath $ReadyMarker) {
    Remove-Item -LiteralPath $ReadyMarker -Force
}
Set-Content -LiteralPath $LogFile -Value "Kenney asset download log | revision=$Revision | destination=$Destination" -Encoding UTF8

function Write-Log {
    param([Parameter(Mandatory = $true)][string]$Message)
    Write-Host $Message
    [IO.File]::AppendAllText($LogFile, $Message + [Environment]::NewLine, [Text.Encoding]::UTF8)
}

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
        $buffer = [Array]::CreateInstance([byte], $signature.Length)
        $read = $stream.Read($buffer, 0, $buffer.Length)
        if ($read -ne $signature.Length) {
            return $false
        }

        for ($index = 0; $index -lt $signature.Length; $index++) {
            if ($buffer[$index] -ne $signature[$index]) {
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

function Invoke-KenneyDownload {
    param(
        [Parameter(Mandatory = $true)][string]$Uri,
        [Parameter(Mandatory = $true)][string]$Target
    )

    $curl = Get-Command "curl.exe" -CommandType Application -ErrorAction SilentlyContinue
    if ($null -ne $curl) {
        Write-Log "  transport=curl.exe"
        $curlArguments = @(
            "--fail",
            "--location",
            "--silent",
            "--show-error",
            "--retry", "3",
            "--retry-delay", "2",
            "--connect-timeout", "20",
            "--max-time", "150",
            "--output", $Target,
            $Uri
        )
        $curlOutput = @(& $curl.Source @curlArguments 2>&1)
        $curlExitCode = $LASTEXITCODE
        if ($curlExitCode -eq 0) {
            return
        }

        $curlMessage = ($curlOutput | ForEach-Object { "$_" }) -join " "
        Write-Log "  curl.exe failed (exit=$curlExitCode): $curlMessage"
        if (Test-Path -LiteralPath $Target) {
            Remove-Item -LiteralPath $Target -Force
        }
        Write-Log "  transport=fallback .NET HttpWebRequest"
    }
    else {
        Write-Log "  transport=.NET HttpWebRequest (curl.exe not found)"
    }

    $request = $null
    $response = $null
    $sourceStream = $null
    $targetStream = $null
    try {
        $request = [System.Net.HttpWebRequest]::Create($Uri)
        $request.Method = "GET"
        $request.UserAgent = "RimClone-KenneyAssetDownloader/1.0"
        $request.Timeout = 120000
        $request.ReadWriteTimeout = 120000

        $response = $request.GetResponse()
        $sourceStream = $response.GetResponseStream()
        $targetStream = [IO.File]::Create($Target)
        $sourceStream.CopyTo($targetStream)
    }
    catch {
        $detail = $_.Exception.Message
        if ($_.Exception -is [System.Net.WebException]) {
            $detail = "$detail (status=$($_.Exception.Status))"
            if ($null -ne $_.Exception.Response -and $_.Exception.Response -is [System.Net.HttpWebResponse]) {
                $httpResponse = [System.Net.HttpWebResponse]$_.Exception.Response
                $detail = "$detail (HTTP $([int]$httpResponse.StatusCode) $($httpResponse.StatusDescription))"
            }
        }
        throw "HTTP download failed: $detail"
    }
    finally {
        if ($null -ne $targetStream) { $targetStream.Dispose() }
        if ($null -ne $sourceStream) { $sourceStream.Dispose() }
        if ($null -ne $response) { $response.Dispose() }
    }
}

try {
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    $Downloaded = 0
    $Kept = 0

    foreach ($Asset in $Assets) {
        $Relative = $Asset.Substring(3)
        $Target = Join-Path $Destination ($Relative.Replace('/', [IO.Path]::DirectorySeparatorChar))
        $ParentDirectory = Split-Path -Parent $Target
        New-Item -ItemType Directory -Force -Path $ParentDirectory | Out-Null

        if (Test-KenneyAsset -Path $Target -RelativePath $Relative) {
            Write-Log "KEEP  $Relative"
            $Kept++
            continue
        }

        if (Test-Path -LiteralPath $Target) {
            Remove-Item -LiteralPath $Target -Force
            Write-Log "REPAIR $Relative"
        }

        $Uri = "$BaseUrl/$Asset"
        $Temporary = "$Target.download"
        if (Test-Path -LiteralPath $Temporary) {
            Remove-Item -LiteralPath $Temporary -Force
        }

        Write-Log "GET   $Uri"
        try {
            Invoke-KenneyDownload -Uri $Uri -Target $Temporary
            if (-not (Test-KenneyAsset -Path $Temporary -RelativePath $Relative)) {
                throw "Downloaded file is empty, truncated, or has an invalid file signature."
            }

            Move-Item -LiteralPath $Temporary -Destination $Target -Force
            $Downloaded++
            Write-Log "OK    $Relative"
        }
        catch {
            if (Test-Path -LiteralPath $Temporary) {
                Remove-Item -LiteralPath $Temporary -Force
            }
            throw "Asset '$Relative' failed: $($_.Exception.Message)"
        }
    }


    # Optional real PBR models. GearboxAssy is deliberately not listed:
    # Khronos removed it from glTF-Sample-Assets because its licensing status
    # does not permit redistributing it as a verified sample.
    $ExternalAssets = @(
        @{
            Uri = "https://raw.githubusercontent.com/mrdoob/three.js/dev/examples/models/gltf/Xbot.glb"
            Relative = "human_base.glb"
        },
        @{
            Uri = "https://raw.githubusercontent.com/CesiumGS/cesium/11c2f951814fc4e01257bfce2e5b2bbbb5e96164/Apps/SampleData/models/CesiumDrone/CesiumDrone.glb"
            Relative = "cesium/CesiumDrone.glb"
        },
        @{
            Uri = "https://raw.githubusercontent.com/CesiumGS/cesium/11c2f951814fc4e01257bfce2e5b2bbbb5e96164/LICENSE.md"
            Relative = "cesium/LICENSE.md"
        },
        @{
            Uri = "https://raw.githubusercontent.com/KhronosGroup/glTF-Sample-Assets/6927e3f720516e33929f0361d564a2c075f4b3d2/Models/SciFiHelmet/glTF/SciFiHelmet.gltf"
            Relative = "khronos/SciFiHelmet/glTF/SciFiHelmet.gltf"
        },
        @{
            Uri = "https://raw.githubusercontent.com/KhronosGroup/glTF-Sample-Assets/6927e3f720516e33929f0361d564a2c075f4b3d2/Models/SciFiHelmet/glTF/SciFiHelmet.bin"
            Relative = "khronos/SciFiHelmet/glTF/SciFiHelmet.bin"
        },
        @{
            Uri = "https://raw.githubusercontent.com/KhronosGroup/glTF-Sample-Assets/6927e3f720516e33929f0361d564a2c075f4b3d2/Models/SciFiHelmet/glTF/SciFiHelmet_BaseColor.png"
            Relative = "khronos/SciFiHelmet/glTF/SciFiHelmet_BaseColor.png"
        },
        @{
            Uri = "https://raw.githubusercontent.com/KhronosGroup/glTF-Sample-Assets/6927e3f720516e33929f0361d564a2c075f4b3d2/Models/SciFiHelmet/glTF/SciFiHelmet_Normal.png"
            Relative = "khronos/SciFiHelmet/glTF/SciFiHelmet_Normal.png"
        },
        @{
            Uri = "https://raw.githubusercontent.com/KhronosGroup/glTF-Sample-Assets/6927e3f720516e33929f0361d564a2c075f4b3d2/Models/SciFiHelmet/glTF/SciFiHelmet_MetallicRoughness.png"
            Relative = "khronos/SciFiHelmet/glTF/SciFiHelmet_MetallicRoughness.png"
        },
        @{
            Uri = "https://raw.githubusercontent.com/KhronosGroup/glTF-Sample-Assets/6927e3f720516e33929f0361d564a2c075f4b3d2/Models/SciFiHelmet/glTF/SciFiHelmet_AmbientOcclusion.png"
            Relative = "khronos/SciFiHelmet/glTF/SciFiHelmet_AmbientOcclusion.png"
        },
        @{
            Uri = "https://raw.githubusercontent.com/KhronosGroup/glTF-Sample-Assets/6927e3f720516e33929f0361d564a2c075f4b3d2/Models/SciFiHelmet/LICENSE.md"
            Relative = "khronos/SciFiHelmet/LICENSE.md"
        }
    )

    $OptionalDownloaded = 0
    $OptionalFailed = 0
    foreach ($External in $ExternalAssets) {
        $Relative = $External.Relative
        $Target = Join-Path $Destination ($Relative.Replace('/', [IO.Path]::DirectorySeparatorChar))
        $ParentDirectory = Split-Path -Parent $Target
        New-Item -ItemType Directory -Force -Path $ParentDirectory | Out-Null

        if (Test-KenneyAsset -Path $Target -RelativePath $Relative) {
            Write-Log "KEEP  optional/$Relative"
            continue
        }

        $Temporary = "$Target.download"
        if (Test-Path -LiteralPath $Temporary) {
            Remove-Item -LiteralPath $Temporary -Force
        }

        Write-Log "GET   optional $($External.Uri)"
        try {
            Invoke-KenneyDownload -Uri $External.Uri -Target $Temporary
            if (-not (Test-KenneyAsset -Path $Temporary -RelativePath $Relative)) {
                throw "Optional download is empty or invalid."
            }
            Move-Item -LiteralPath $Temporary -Destination $Target -Force
            $OptionalDownloaded++
            Write-Log "OK    optional/$Relative"
        }
        catch {
            if (Test-Path -LiteralPath $Temporary) {
                Remove-Item -LiteralPath $Temporary -Force
            }
            $OptionalFailed++
            Write-Log "OPTIONAL-FAILED $Relative : $($_.Exception.Message)"
        }
    }

    Write-Log "OPTIONAL summary downloaded=$OptionalDownloaded failed=$OptionalFailed total=$($ExternalAssets.Count)"

    Set-Content -LiteralPath $ReadyMarker -Value "revision=$Revision; downloaded=$Downloaded; kept=$Kept; optionalDownloaded=$OptionalDownloaded; optionalFailed=$OptionalFailed" -Encoding ASCII
    Write-Log "DONE  downloaded=$Downloaded kept=$Kept total=$($Assets.Count)"
    Write-Log "READY $ReadyMarker"
}
catch {
    $failure = $_ | Out-String
    [IO.File]::AppendAllText($LogFile, "FAILED" + [Environment]::NewLine + $failure + [Environment]::NewLine, [Text.Encoding]::UTF8)
    [Console]::Error.WriteLine($failure)
    [Console]::Error.WriteLine("Kenney downloader log: $LogFile")
    exit 1
}
