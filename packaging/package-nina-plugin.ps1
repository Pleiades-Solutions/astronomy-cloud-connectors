[CmdletBinding()]
param(
    [string]$Configuration = "Release",
    [string]$Version = "0.1.0.0",
    [string]$PackageUrl = "",
    [string]$OutputDirectory = "",
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"
$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$dotnetRoot = Split-Path -Parent $scriptRoot
$project = Join-Path $dotnetRoot "src/AstronomyCloud.NinaPlugin/AstronomyCloud.NinaPlugin.csproj"
$license = Join-Path $dotnetRoot "LICENSE"

if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $dotnetRoot "artifacts/nina"
}

$versionParts = $Version.Split(".")
if ($versionParts.Count -ne 4 -or ($versionParts | Where-Object { $_ -notmatch "^\d+$" }).Count -ne 0) {
    throw "Version must use N.I.N.A.'s four-part numeric format, for example 0.1.0.0."
}

$publishDirectory = Join-Path $OutputDirectory "publish"
$stagingDirectory = Join-Path $OutputDirectory "staging"
$archivePath = Join-Path $OutputDirectory "AstronomyCloud.NinaPlugin-$Version.zip"
$checksumPath = "$archivePath.sha256"
$manifestPath = Join-Path $OutputDirectory "manifest.json"

New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $publishDirectory, $stagingDirectory
New-Item -ItemType Directory -Force -Path $publishDirectory, $stagingDirectory | Out-Null

if (-not $SkipBuild) {
    dotnet publish $project `
        --configuration $Configuration `
        --runtime win-x64 `
        --self-contained false `
        -p:Version=$Version `
        -p:AssemblyVersion=$Version `
        -p:FileVersion=$Version `
        --output $publishDirectory

    if ($LASTEXITCODE -ne 0) {
        throw "The N.I.N.A. plugin publish failed."
    }
}

if (-not (Test-Path $publishDirectory)) {
    throw "Publish output does not exist: $publishDirectory"
}
if (-not (Test-Path $license)) {
    throw "The MPL-2.0 license file does not exist: $license"
}

$coreDependenciesPath = Join-Path $dotnetRoot "src/AstronomyCloud.ConnectorCore/bin/$Configuration/net8.0/AstronomyCloud.ConnectorCore.deps.json"
if (-not (Test-Path $coreDependenciesPath)) {
    throw "The connector core dependency manifest does not exist: $coreDependenciesPath"
}

$requiredFiles = [System.Collections.Generic.HashSet[string]]::new(
    [System.StringComparer]::OrdinalIgnoreCase)
[void]$requiredFiles.Add("AstronomyCloud.NinaPlugin.dll")

$coreDependencies = Get-Content -Raw -Path $coreDependenciesPath | ConvertFrom-Json
$coreTarget = $coreDependencies.targets.PSObject.Properties | Select-Object -First 1
foreach ($library in $coreTarget.Value.PSObject.Properties) {
    if ($null -ne $library.Value.runtime) {
        foreach ($asset in $library.Value.runtime.PSObject.Properties) {
            [void]$requiredFiles.Add([System.IO.Path]::GetFileName($asset.Name))
        }
    }

    if ($null -ne $library.Value.runtimeTargets) {
        foreach ($asset in $library.Value.runtimeTargets.PSObject.Properties) {
            if ($asset.Name -like "runtimes/win-x64/*") {
                [void]$requiredFiles.Add([System.IO.Path]::GetFileName($asset.Name))
            }
        }
    }
}

Get-ChildItem -Path $publishDirectory -Recurse -File |
    Where-Object { $requiredFiles.Contains($_.Name) } |
    ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $stagingDirectory $_.Name)
    }

$pluginAssembly = Join-Path $stagingDirectory "AstronomyCloud.NinaPlugin.dll"
if (-not (Test-Path $pluginAssembly)) {
    throw "The packaged output does not contain AstronomyCloud.NinaPlugin.dll."
}

foreach ($requiredFile in $requiredFiles) {
    if (-not (Test-Path (Join-Path $stagingDirectory $requiredFile))) {
        throw "The packaged output is missing a connector runtime dependency: $requiredFile"
    }
}
Copy-Item -LiteralPath $license -Destination (Join-Path $stagingDirectory "LICENSE")

Remove-Item -Force -ErrorAction SilentlyContinue $archivePath
Compress-Archive -Path (Join-Path $stagingDirectory "*") -DestinationPath $archivePath -CompressionLevel Optimal
$checksum = (Get-FileHash -Path $archivePath -Algorithm SHA256).Hash.ToUpperInvariant()
Set-Content -Path $checksumPath -Value "$checksum  $(Split-Path -Leaf $archivePath)" -Encoding utf8NoBOM

$effectivePackageUrl = if ([string]::IsNullOrWhiteSpace($PackageUrl)) {
    "https://github.com/Pleiades-Solutions/astronomy-cloud-connectors/releases/download/v$Version/$(Split-Path -Leaf $archivePath)"
} else {
    $PackageUrl
}

$manifest = [ordered]@{
    Name = "Astronomy Cloud"
    Identifier = "b41d5dc6-5b0a-44da-a765-2a2cfe19e3ee"
    Channel = "Beta"
    Version = [ordered]@{
        Major = $versionParts[0]
        Minor = $versionParts[1]
        Patch = $versionParts[2]
        Build = $versionParts[3]
    }
    Author = "Pleiades Solutions"
    Homepage = "https://cloud.astronomy.store/"
    Repository = "https://github.com/Pleiades-Solutions/astronomy-cloud-connectors"
    License = "MPL-2.0"
    LicenseURL = "https://www.mozilla.org/en-US/MPL/2.0/"
    Tags = @("cloud", "upload", "sync", "astrophotography", "nina")
    MinimumApplicationVersion = [ordered]@{
        Major = "3"
        Minor = "2"
        Patch = "0"
        Build = "9001"
    }
    Descriptions = [ordered]@{
        ShortDescription = "Automatically imports completed N.I.N.A. captures into Astronomy Cloud."
        LongDescription = "Captures are persisted in a resumable local queue and uploaded without blocking the imaging sequence. The plugin never propagates file deletions."
        FeaturedImageURL = ""
        ScreenshotURL = ""
        AltScreenshotURL = ""
    }
    Installer = [ordered]@{
        URL = $effectivePackageUrl
        Type = "ARCHIVE"
        Checksum = $checksum
        ChecksumType = "SHA256"
    }
}

$manifest | ConvertTo-Json -Depth 8 | Set-Content -Path $manifestPath -Encoding utf8NoBOM
Write-Output "Archive: $archivePath"
Write-Output "SHA256: $checksum"
Write-Output "Manifest: $manifestPath"
