[CmdletBinding()]
param(
    [string]$Configuration = "Release",
    [string]$Version = "0.1.0.0",
    [string]$PackageUrl = "",
    [string]$OutputDirectory = "",
    [switch]$SkipBuild,
    [switch]$AllowUnsignedLocal,
    [switch]$VerifyExistingSignatures
)

$ErrorActionPreference = "Stop"
if ($AllowUnsignedLocal -and $VerifyExistingSignatures) {
    throw "AllowUnsignedLocal and VerifyExistingSignatures cannot be combined."
}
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
$artifactSuffix = if ($AllowUnsignedLocal) { "-unsigned-local" } else { "" }
$archivePath = Join-Path `
    $OutputDirectory `
    "AstronomyCloud.NinaPlugin-$Version$artifactSuffix.zip"
$checksumPath = "$archivePath.sha256"
$manifestPath = Join-Path $OutputDirectory "manifest.json"
$evidencePath = "$archivePath.authenticode.json"
Remove-Item `
    $archivePath, $checksumPath, $manifestPath, $evidencePath `
    -Force `
    -ErrorAction SilentlyContinue

function Resolve-SignTool {
    $command = Get-Command "signtool.exe" -ErrorAction SilentlyContinue
    if ($command) {
        return $command.Source
    }

    $kitsRoot = (
        Get-ItemProperty `
            "HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots" `
            -ErrorAction SilentlyContinue
    ).KitsRoot10
    if ($kitsRoot) {
        $candidate = Get-ChildItem `
            (Join-Path $kitsRoot "bin") `
            -Filter "signtool.exe" `
            -File `
            -Recurse `
            -ErrorAction SilentlyContinue |
            Where-Object { $_.DirectoryName -match "\\x64$" } |
            Sort-Object -Property FullName -Descending |
            Select-Object -First 1
        if ($candidate) {
            return $candidate.FullName
        }
    }
    throw "signtool.exe is required for release packaging."
}

function Sign-And-VerifyPluginAssembly {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$SignTool,
        [Parameter(Mandatory = $true)][string]$Thumbprint
    )

    $timestampUrl = if ($env:WINDOWS_TIMESTAMP_URL) {
        $env:WINDOWS_TIMESTAMP_URL
    } else {
        "http://timestamp.digicert.com"
    }
    & $SignTool sign `
        /sha1 $Thumbprint `
        /fd SHA256 `
        /tr $timestampUrl `
        /td SHA256 `
        /d "Astronomy Cloud N.I.N.A. Plugin" `
        $Path
    if ($LASTEXITCODE -ne 0) {
        throw "Authenticode signing failed for $(Split-Path -Leaf $Path)."
    }
    Assert-PluginAssemblySignature -Path $Path -SignTool $SignTool
}

function Assert-PluginAssemblySignature {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$SignTool
    )

    & $SignTool verify /pa /all /v $Path
    if ($LASTEXITCODE -ne 0) {
        throw "Authenticode verification failed for $(Split-Path -Leaf $Path)."
    }
    $signature = Get-AuthenticodeSignature -FilePath $Path
    if ($signature.Status -ne [System.Management.Automation.SignatureStatus]::Valid -or
        -not $signature.TimeStamperCertificate) {
        throw "The plugin signature is invalid or not timestamped: $(Split-Path -Leaf $Path)."
    }
}

New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $stagingDirectory
if (-not $SkipBuild) {
    Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $publishDirectory
}
New-Item -ItemType Directory -Force -Path $publishDirectory, $stagingDirectory |
    Out-Null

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

if (-not $AllowUnsignedLocal) {
    $signTool = Resolve-SignTool
    $signedAssemblies = Get-ChildItem `
        -Path $stagingDirectory `
        -Filter "AstronomyCloud.*.dll" `
        -File
    if (-not $signedAssemblies) {
        throw "No Astronomy Cloud plugin assembly was available for signing."
    }
    if ($VerifyExistingSignatures) {
        $signedAssemblies | ForEach-Object {
            Assert-PluginAssemblySignature `
                -Path $_.FullName `
                -SignTool $signTool
        }
    } else {
        if ([string]::IsNullOrWhiteSpace($env:WINDOWS_SIGNING_CERT_SHA1)) {
            throw "WINDOWS_SIGNING_CERT_SHA1 is required unless existing Artifact Signing signatures are being verified."
        }
        $signedAssemblies | ForEach-Object {
            Sign-And-VerifyPluginAssembly `
                -Path $_.FullName `
                -SignTool $signTool `
                -Thumbprint $env:WINDOWS_SIGNING_CERT_SHA1
        }
    }
} else {
    Write-Warning "Creating an explicitly unsigned local N.I.N.A. package; it is not a release artifact."
}

Remove-Item -Force -ErrorAction SilentlyContinue $archivePath
Compress-Archive -Path (Join-Path $stagingDirectory "*") -DestinationPath $archivePath -CompressionLevel Optimal
$checksum = (Get-FileHash -Path $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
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
$evidence = [ordered]@{
    schemaVersion = 1
    artifact = Split-Path -Leaf $archivePath
    sha256 = $checksum
    signed = -not $AllowUnsignedLocal
    signedAssemblies = -not $AllowUnsignedLocal
    verified = -not $AllowUnsignedLocal
    signatureType = if ($AllowUnsignedLocal) { $null } else { "Authenticode" }
    architecture = "x64"
}
$evidence |
    ConvertTo-Json -Depth 4 |
    Set-Content -Path $evidencePath -Encoding utf8NoBOM
Write-Output "Archive: $archivePath"
Write-Output "SHA256: $checksum"
Write-Output "Manifest: $manifestPath"
Write-Output "Authenticode evidence: $evidencePath"
