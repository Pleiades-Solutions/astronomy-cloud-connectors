param(
    [string]$ArtifactsDirectory = "artifacts/win-x64",
    [string]$OutputDirectory = "artifacts/installers"
)

$ErrorActionPreference = "Stop"
$artifacts = (Resolve-Path $ArtifactsDirectory).Path
$output = [System.IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $output -Force | Out-Null
Copy-Item "LICENSE" "$artifacts/LICENSE" -Force
Copy-Item `
    "packaging/install-windows-service.ps1" `
    "$artifacts/install-user-background-sync.ps1" `
    -Force

if ($env:WINDOWS_SIGNING_CERT_SHA1) {
    if (-not (Get-Command "signtool.exe" -ErrorAction SilentlyContinue)) {
        throw "signtool.exe is required when WINDOWS_SIGNING_CERT_SHA1 is set."
    }
    Get-ChildItem $artifacts -Filter "*.exe" -Recurse | ForEach-Object {
        & signtool.exe sign /sha1 $env:WINDOWS_SIGNING_CERT_SHA1 /fd SHA256 /tr "http://timestamp.digicert.com" /td SHA256 $_.FullName
        if ($LASTEXITCODE -ne 0) { throw "Authenticode signing failed." }
    }
}

dotnet build "packaging/windows/AstronomyCloud.Sync.Installer.wixproj" `
    --configuration Release `
    -p:PublishDirectory="$artifacts" `
    -p:OutputPath="$output"
if ($LASTEXITCODE -ne 0) { throw "MSI packaging failed." }

$msi = Get-ChildItem $output -Filter "*.msi" -Recurse | Select-Object -First 1
if (-not $msi) { throw "The MSI package was not produced." }
if ($env:WINDOWS_SIGNING_CERT_SHA1) {
    & signtool.exe sign /sha1 $env:WINDOWS_SIGNING_CERT_SHA1 /fd SHA256 /tr "http://timestamp.digicert.com" /td SHA256 $msi.FullName
    if ($LASTEXITCODE -ne 0) { throw "MSI signing failed." }
}
