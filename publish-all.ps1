$ErrorActionPreference = "Stop"

$dotnetCommand = if ($env:DOTNET_COMMAND) { $env:DOTNET_COMMAND } else { "dotnet" }
$configuration = if ($env:CONFIGURATION) { $env:CONFIGURATION } else { "Release" }
$outputRoot = if ($env:OUTPUT_ROOT) { $env:OUTPUT_ROOT } else { "artifacts" }
$rids = @("win-x64", "osx-x64", "osx-arm64", "linux-x64", "linux-arm64")

foreach ($rid in $rids) {
    & $dotnetCommand publish `
        "src/AstronomyCloud.Sync.Cli/AstronomyCloud.Sync.Cli.csproj" `
        --configuration $configuration `
        --runtime $rid `
        --self-contained true `
        --output "$outputRoot/$rid/cli" `
        -p:PublishSingleFile=true `
        -p:PublishTrimmed=false `
        -p:DebugType=None `
        -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { throw "CLI publication failed for $rid" }

    & $dotnetCommand publish `
        "src/AstronomyCloud.Sync.Gui/AstronomyCloud.Sync.Gui.csproj" `
        --configuration $configuration `
        --runtime $rid `
        --self-contained true `
        --output "$outputRoot/$rid/gui" `
        -p:PublishSingleFile=true `
        -p:PublishTrimmed=false `
        -p:DebugType=None `
        -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { throw "GUI publication failed for $rid" }
}

if ($env:WINDOWS_SIGNING_CERT_SHA1) {
    if (-not (Get-Command "signtool.exe" -ErrorAction SilentlyContinue)) {
        throw "signtool.exe is required when WINDOWS_SIGNING_CERT_SHA1 is set."
    }
    Get-ChildItem "$outputRoot/win-x64" -Filter "*.exe" -Recurse | ForEach-Object {
        & signtool.exe sign /sha1 $env:WINDOWS_SIGNING_CERT_SHA1 /fd SHA256 /tr "http://timestamp.digicert.com" /td SHA256 $_.FullName
        if ($LASTEXITCODE -ne 0) { throw "Authenticode signing failed" }
    }
}
