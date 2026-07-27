[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern("^\d+\.\d+\.\d+$")]
    [string]$Version,
    [string]$ArtifactsDirectory = "artifacts/win-x64",
    [string]$NinaArchivePath = "",
    [string]$SetupExecutablePath = "",
    [string]$OutputDirectory = "artifacts/installers",
    [switch]$AllowUnsignedLocal,
    [switch]$VerifyExistingSignatures,
    [switch]$FinalizeExternalMsi
)

$ErrorActionPreference = "Stop"
if ($AllowUnsignedLocal -and
    ($VerifyExistingSignatures -or $FinalizeExternalMsi)) {
    throw "AllowUnsignedLocal cannot be combined with external signing modes."
}
if ($FinalizeExternalMsi -and $VerifyExistingSignatures) {
    throw "FinalizeExternalMsi must be invoked separately after signing."
}
$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$dotnetRoot = Split-Path -Parent $scriptRoot
$artifacts = [System.IO.Path]::GetFullPath(
    (Join-Path $dotnetRoot $ArtifactsDirectory))
$output = [System.IO.Path]::GetFullPath(
    (Join-Path $dotnetRoot $OutputDirectory))
$staging = Join-Path $dotnetRoot "artifacts/windows-package-staging"
$buildOutput = Join-Path $dotnetRoot "artifacts/windows-installer-build"
$artifactSuffix = if ($AllowUnsignedLocal) { "-unsigned-local" } else { "" }
$artifactName = "astronomy-cloud-sync-$Version-win-x64$artifactSuffix"
$msi = Join-Path $output "$artifactName.msi"
$timestampUrl = if ($env:WINDOWS_TIMESTAMP_URL) {
    $env:WINDOWS_TIMESTAMP_URL
} else {
    "http://timestamp.digicert.com"
}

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

function Get-CodeSigningCertificate {
    param([Parameter(Mandatory = $true)][string]$Thumbprint)

    $normalized = $Thumbprint.Replace(" ", "").ToUpperInvariant()
    $certificate = @(
        Get-Item "Cert:\CurrentUser\My\$normalized" -ErrorAction SilentlyContinue
        Get-Item "Cert:\LocalMachine\My\$normalized" -ErrorAction SilentlyContinue
    ) | Where-Object { $null -ne $_ } | Select-Object -First 1
    if (-not $certificate) {
        throw "WINDOWS_SIGNING_CERT_SHA1 does not identify an installed certificate."
    }
    if (-not $certificate.HasPrivateKey) {
        throw "The Windows signing certificate has no private key."
    }
    if ($certificate.NotAfter -le [DateTime]::UtcNow) {
        throw "The Windows signing certificate is expired."
    }
    $codeSigningOid = "1.3.6.1.5.5.7.3.3"
    $allowsCodeSigning = $certificate.Extensions |
        Where-Object { $_ -is [System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension] } |
        ForEach-Object { $_.EnhancedKeyUsages } |
        Where-Object { $_.Value -eq $codeSigningOid }
    if (-not $allowsCodeSigning) {
        throw "The Windows certificate is not valid for code signing."
    }
    return $certificate
}

function Sign-And-Verify {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$SignTool,
        [Parameter(Mandatory = $true)][string]$Thumbprint
    )

    & $SignTool sign `
        /sha1 $Thumbprint `
        /fd SHA256 `
        /tr $timestampUrl `
        /td SHA256 `
        /d "Astronomy Cloud Sync" `
        $Path
    if ($LASTEXITCODE -ne 0) {
        throw "Authenticode signing failed for $(Split-Path -Leaf $Path)."
    }
    return Assert-AuthenticodeSignature -Path $Path -SignTool $SignTool
}

function Assert-AuthenticodeSignature {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$SignTool
    )

    & $SignTool verify /pa /all /v $Path
    if ($LASTEXITCODE -ne 0) {
        throw "Authenticode verification failed for $(Split-Path -Leaf $Path)."
    }
    $signature = Get-AuthenticodeSignature -FilePath $Path
    if ($signature.Status -ne [System.Management.Automation.SignatureStatus]::Valid) {
        throw "PowerShell rejected the Authenticode signature for $(Split-Path -Leaf $Path)."
    }
    if (-not $signature.TimeStamperCertificate) {
        throw "The Authenticode signature is not timestamped for $(Split-Path -Leaf $Path)."
    }
    return $signature
}

function Assert-X64Executable {
    param([Parameter(Mandatory = $true)][string]$Path)

    $stream = [System.IO.File]::OpenRead($Path)
    try {
        $reader = [System.IO.BinaryReader]::new($stream)
        if ($reader.ReadUInt16() -ne 0x5A4D) {
            throw "$(Split-Path -Leaf $Path) is not a Windows PE executable."
        }
        $stream.Position = 0x3C
        $peOffset = $reader.ReadInt32()
        $stream.Position = $peOffset
        if ($reader.ReadUInt32() -ne 0x00004550) {
            throw "$(Split-Path -Leaf $Path) has an invalid PE header."
        }
        $machine = $reader.ReadUInt16()
        if ($machine -ne 0x8664) {
            throw "$(Split-Path -Leaf $Path) is not an x64 Windows executable."
        }
    } finally {
        $stream.Dispose()
    }
}

if ($FinalizeExternalMsi) {
    if (-not (Test-Path $msi)) {
        throw "The externally signed MSI does not exist: $msi"
    }
    $signTool = Resolve-SignTool
    $signature = Assert-AuthenticodeSignature `
        -Path $msi `
        -SignTool $signTool
    $hash = (Get-FileHash -Path $msi -Algorithm SHA256).Hash.ToLowerInvariant()
    [System.IO.File]::WriteAllText(
        "$msi.sha256",
        "$hash  $(Split-Path -Leaf $msi)`n",
        [System.Text.UTF8Encoding]::new($false))
    $evidence = [ordered]@{
        schemaVersion = 1
        artifact = Split-Path -Leaf $msi
        sha256 = $hash
        signed = $true
        verified = $true
        signatureType = "Authenticode"
        architecture = "x64"
        certificateSubject = $signature.SignerCertificate.Subject
        certificateThumbprint = $signature.SignerCertificate.Thumbprint
        timestampSubject = $signature.TimeStamperCertificate.Subject
    }
    $evidencePath = "$msi.authenticode.json"
    $evidence |
        ConvertTo-Json -Depth 4 |
        Set-Content -Path $evidencePath -Encoding utf8NoBOM
    Write-Output "MSI: $msi"
    Write-Output "SHA256: $hash"
    Write-Output "Authenticode evidence: $evidencePath"
    exit 0
}

if (-not (Test-Path (Join-Path $artifacts "cli/astronomy-cloud-sync.exe")) -or
    -not (Test-Path (Join-Path $artifacts "gui/AstronomyCloud.Sync.exe")) -or
    -not (Test-Path (Join-Path $artifacts "updater/AstronomyCloud.Sync.Updater.exe"))) {
    throw "Windows publish output is incomplete. Run publish-all.ps1 first."
}

if ([string]::IsNullOrWhiteSpace($NinaArchivePath)) {
    $NinaArchivePath = Join-Path `
        $dotnetRoot `
        "artifacts/nina/AstronomyCloud.NinaPlugin-$Version.0.zip"
} elseif (-not [System.IO.Path]::IsPathRooted($NinaArchivePath)) {
    $NinaArchivePath = Join-Path $dotnetRoot $NinaArchivePath
}
$NinaArchivePath = [System.IO.Path]::GetFullPath($NinaArchivePath)
if (-not (Test-Path $NinaArchivePath)) {
    throw "The N.I.N.A. plugin archive is required: $NinaArchivePath"
}

if ([string]::IsNullOrWhiteSpace($SetupExecutablePath) -and
    $env:SETUP_EXECUTABLE) {
    $SetupExecutablePath = $env:SETUP_EXECUTABLE
}
if (-not [string]::IsNullOrWhiteSpace($SetupExecutablePath) -and
    -not [System.IO.Path]::IsPathRooted($SetupExecutablePath)) {
    $SetupExecutablePath = Join-Path $dotnetRoot $SetupExecutablePath
}
if (-not [string]::IsNullOrWhiteSpace($SetupExecutablePath)) {
    $SetupExecutablePath = [System.IO.Path]::GetFullPath($SetupExecutablePath)
}
if (-not $AllowUnsignedLocal -and
    ([string]::IsNullOrWhiteSpace($SetupExecutablePath) -or
     -not (Test-Path $SetupExecutablePath))) {
    throw "SetupExecutablePath must identify the native astronomy-cloud-setup.exe binary."
}
Assert-X64Executable (Join-Path $artifacts "cli/astronomy-cloud-sync.exe")
Assert-X64Executable (Join-Path $artifacts "gui/AstronomyCloud.Sync.exe")
Assert-X64Executable (Join-Path $artifacts "updater/AstronomyCloud.Sync.Updater.exe")
if (-not [string]::IsNullOrWhiteSpace($SetupExecutablePath)) {
    Assert-X64Executable $SetupExecutablePath
}
if ($AllowUnsignedLocal -and
    ([string]::IsNullOrWhiteSpace($SetupExecutablePath) -or
     -not (Test-Path $SetupExecutablePath))) {
    Write-Warning "The unsigned local MSI will not include astronomy-cloud-setup.exe."
    $SetupExecutablePath = ""
}

$signTool = $null
$certificate = $null
if (-not $AllowUnsignedLocal -and -not $VerifyExistingSignatures) {
    if ([string]::IsNullOrWhiteSpace($env:WINDOWS_SIGNING_CERT_SHA1)) {
        throw "WINDOWS_SIGNING_CERT_SHA1 is required unless existing Artifact Signing signatures are being verified."
    }
    $signTool = Resolve-SignTool
    $certificate = Get-CodeSigningCertificate $env:WINDOWS_SIGNING_CERT_SHA1
} elseif ($VerifyExistingSignatures) {
    $signTool = Resolve-SignTool
} else {
    Write-Warning "Creating an explicitly unsigned local MSI; it is not a release artifact."
}

Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $staging, $buildOutput
New-Item -ItemType Directory -Path $staging, $buildOutput, $output -Force |
    Out-Null
Remove-Item `
    $msi, "$msi.sha256", "$msi.authenticode.json" `
    -Force `
    -ErrorAction SilentlyContinue
Copy-Item (Join-Path $artifacts "cli") $staging -Recurse -Force
Copy-Item (Join-Path $artifacts "gui") $staging -Recurse -Force
Copy-Item (Join-Path $artifacts "updater") $staging -Recurse -Force
Copy-Item (Join-Path $dotnetRoot "LICENSE") (Join-Path $staging "LICENSE")
Copy-Item `
    (Join-Path $scriptRoot "install-windows-service.ps1") `
    (Join-Path $staging "install-user-background-sync.ps1")
$ninaDirectory = Join-Path $staging "connectors/nina"
New-Item -ItemType Directory -Path $ninaDirectory -Force | Out-Null
$ninaStableArchive = Join-Path $ninaDirectory "AstronomyCloud.NinaPlugin.zip"
Copy-Item $NinaArchivePath $ninaStableArchive -Force
$ninaHash = (Get-FileHash -Path $ninaStableArchive -Algorithm SHA256).Hash.ToLowerInvariant()
[System.IO.File]::WriteAllText(
    "$ninaStableArchive.sha256",
    "$ninaHash  AstronomyCloud.NinaPlugin.zip`n",
    [System.Text.UTF8Encoding]::new($false))
if (-not [string]::IsNullOrWhiteSpace($SetupExecutablePath)) {
    $setupDirectory = Join-Path $staging "connectors/setup"
    New-Item -ItemType Directory -Path $setupDirectory -Force | Out-Null
    $setupDestination = Join-Path $setupDirectory "astronomy-cloud-setup.exe"
    Copy-Item `
        $SetupExecutablePath `
        $setupDestination `
        -Force
}

if ($VerifyExistingSignatures) {
    Get-ChildItem $staging -Filter "*.exe" -Recurse | ForEach-Object {
        [void](Assert-AuthenticodeSignature `
            -Path $_.FullName `
            -SignTool $signTool)
    }
} elseif (-not $AllowUnsignedLocal) {
    Get-ChildItem $staging -Filter "*.exe" -Recurse | ForEach-Object {
        [void](Sign-And-Verify `
            -Path $_.FullName `
            -SignTool $signTool `
            -Thumbprint $certificate.Thumbprint)
    }
}
if (-not [string]::IsNullOrWhiteSpace($SetupExecutablePath)) {
    $setupHash = (
        Get-FileHash -Path $setupDestination -Algorithm SHA256
    ).Hash.ToLowerInvariant()
    [System.IO.File]::WriteAllText(
        "$setupDestination.sha256",
        "$setupHash  astronomy-cloud-setup.exe`n",
        [System.Text.UTF8Encoding]::new($false))
}

$wixProject = Join-Path $scriptRoot "windows/AstronomyCloud.Sync.Installer.wixproj"
dotnet build $wixProject `
    --configuration Release `
    --output $buildOutput `
    -p:PublishDirectory="$staging" `
    -p:InstallerVersion="$Version" `
    -p:InstallerArtifactName="$artifactName"
if ($LASTEXITCODE -ne 0) {
    throw "MSI packaging failed."
}

$builtMsi = Join-Path $buildOutput "$artifactName.msi"
if (-not (Test-Path $builtMsi)) {
    throw "The expected MSI package was not produced: $builtMsi"
}
$signature = $null
if (-not $AllowUnsignedLocal -and -not $VerifyExistingSignatures) {
    $signature = Sign-And-Verify `
        -Path $builtMsi `
        -SignTool $signTool `
        -Thumbprint $certificate.Thumbprint
}
Copy-Item $builtMsi $msi -Force
if (-not $AllowUnsignedLocal -and -not $VerifyExistingSignatures) {
    $copiedSignature = Get-AuthenticodeSignature -FilePath $msi
    if ($copiedSignature.Status -ne [System.Management.Automation.SignatureStatus]::Valid) {
        Remove-Item $msi -Force -ErrorAction SilentlyContinue
        throw "The copied MSI no longer has a valid Authenticode signature."
    }
}

if (-not $VerifyExistingSignatures) {
    $hash = (Get-FileHash -Path $msi -Algorithm SHA256).Hash.ToLowerInvariant()
    [System.IO.File]::WriteAllText(
        "$msi.sha256",
        "$hash  $(Split-Path -Leaf $msi)`n",
        [System.Text.UTF8Encoding]::new($false))

    $evidence = [ordered]@{
        schemaVersion = 1
        artifact = Split-Path -Leaf $msi
        sha256 = $hash
        signed = -not $AllowUnsignedLocal
        verified = -not $AllowUnsignedLocal
        signatureType = if ($AllowUnsignedLocal) { $null } else { "Authenticode" }
        architecture = "x64"
        certificateSubject = if ($signature) { $signature.SignerCertificate.Subject } else { $null }
        certificateThumbprint = if ($signature) {
            $signature.SignerCertificate.Thumbprint
        } else {
            $null
        }
        timestampSubject = if ($signature) {
            $signature.TimeStamperCertificate.Subject
        } else {
            $null
        }
    }
    $evidencePath = "$msi.authenticode.json"
    $evidence |
        ConvertTo-Json -Depth 4 |
        Set-Content -Path $evidencePath -Encoding utf8NoBOM
} else {
    $hash = "pending-external-signature"
    $evidencePath = "pending-external-signature"
}

Write-Output "MSI: $msi"
Write-Output "SHA256: $hash"
Write-Output "Authenticode evidence: $evidencePath"
