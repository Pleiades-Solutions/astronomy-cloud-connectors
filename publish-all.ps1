[CmdletBinding()]
param(
    [string]$Version = $(if ($env:VERSION) { $env:VERSION } else { "0.0.0" }),
    [string[]]$RuntimeIdentifiers
)

$ErrorActionPreference = "Stop"
$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
Push-Location $scriptRoot
$dotnetCommand = if ($env:DOTNET_COMMAND) { $env:DOTNET_COMMAND } else { "dotnet" }
$configuration = if ($env:CONFIGURATION) { $env:CONFIGURATION } else { "Release" }
$outputRoot = if ($env:OUTPUT_ROOT) { $env:OUTPUT_ROOT } else { "artifacts" }
$releaseMode = if ($env:RELEASE_MODE) { $env:RELEASE_MODE } else { "local" }
$supportedRids = @("win-x64", "osx-x64", "osx-arm64", "linux-x64", "linux-arm64")
if (-not $RuntimeIdentifiers -or $RuntimeIdentifiers.Count -eq 0) {
    $RuntimeIdentifiers = if ($env:RIDS) {
        $env:RIDS.Split(
            @(" ", ",", ";"),
            [System.StringSplitOptions]::RemoveEmptyEntries)
    } else {
        $supportedRids
    }
}

try {
    if ($Version -notmatch "^\d+\.\d+\.\d+$") {
        throw "Version must be a three-part numeric version such as 0.1.2."
    }

    $updateKeyArguments = @()
    $defaultUpdatePublicKey = Join-Path `
        $scriptRoot `
        "packaging/trust/connector-update-public-key.pem"
    $updatePublicKeySource = if ($env:UPDATE_PUBLIC_KEY_FILE) {
        $env:UPDATE_PUBLIC_KEY_FILE
    } elseif (Test-Path $defaultUpdatePublicKey) {
        $defaultUpdatePublicKey
    } else {
        ""
    }
    if ($updatePublicKeySource) {
        $updatePublicKey = (Resolve-Path $updatePublicKeySource).Path
        if ((Get-Item $updatePublicKey).Length -eq 0) {
            throw "UPDATE_PUBLIC_KEY_FILE does not contain a public key."
        }
        $updateKeyArguments = @("-p:ConnectorUpdatePublicKeyFile=$updatePublicKey")
    } elseif ($releaseMode -eq "release") {
        throw "UPDATE_PUBLIC_KEY_FILE is required for a release build."
    }
    if ($env:UPDATE_MANIFEST_URL) {
        $parsedUpdateManifest = $null
        if (-not [Uri]::TryCreate(
                $env:UPDATE_MANIFEST_URL,
                [UriKind]::Absolute,
                [ref]$parsedUpdateManifest) -or
            $parsedUpdateManifest.Scheme -ne [Uri]::UriSchemeHttps) {
            throw "UPDATE_MANIFEST_URL must use HTTPS."
        }
        $updateKeyArguments += "-p:ConnectorUpdateManifestUrl=$($parsedUpdateManifest.AbsoluteUri)"
    } elseif ($releaseMode -eq "release") {
        throw "UPDATE_MANIFEST_URL is required for a release build."
    }

    foreach ($rid in $RuntimeIdentifiers) {
        if ($rid -notin $supportedRids) {
            throw "Unsupported runtime identifier: $rid"
        }

        $commonArguments = @(
            "--configuration", $configuration,
            "--runtime", $rid,
            "--self-contained", "true",
            "-p:PublishSingleFile=true",
            "-p:PublishTrimmed=false",
            "-p:DebugType=None",
            "-p:DebugSymbols=false",
            "-p:Version=$Version",
            "-p:AssemblyVersion=$Version.0",
            "-p:FileVersion=$Version.0"
        ) + $updateKeyArguments

        & $dotnetCommand publish `
            "src/AstronomyCloud.Sync.Cli/AstronomyCloud.Sync.Cli.csproj" `
            --output "$outputRoot/$rid/cli" `
            @commonArguments
        if ($LASTEXITCODE -ne 0) { throw "CLI publication failed for $rid" }

        & $dotnetCommand publish `
            "src/AstronomyCloud.Sync.Gui/AstronomyCloud.Sync.Gui.csproj" `
            --output "$outputRoot/$rid/gui" `
            @commonArguments
        if ($LASTEXITCODE -ne 0) { throw "GUI publication failed for $rid" }

        & $dotnetCommand publish `
            "src/AstronomyCloud.Sync.Updater/AstronomyCloud.Sync.Updater.csproj" `
            --output "$outputRoot/$rid/updater" `
            @commonArguments
        if ($LASTEXITCODE -ne 0) { throw "Updater publication failed for $rid" }
    }
} finally {
    Pop-Location
}
