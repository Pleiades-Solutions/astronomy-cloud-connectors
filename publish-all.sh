#!/usr/bin/env bash
set -euo pipefail

dotnet_command="${DOTNET_COMMAND:-dotnet}"
configuration="${CONFIGURATION:-Release}"
output_root="${OUTPUT_ROOT:-artifacts}"
rids=(win-x64 osx-x64 osx-arm64 linux-x64 linux-arm64)

for rid in "${rids[@]}"; do
  "$dotnet_command" publish \
    src/AstronomyCloud.Sync.Cli/AstronomyCloud.Sync.Cli.csproj \
    --configuration "$configuration" \
    --runtime "$rid" \
    --self-contained true \
    --output "$output_root/$rid/cli" \
    -p:PublishSingleFile=true \
    -p:PublishTrimmed=false \
    -p:DebugType=None \
    -p:DebugSymbols=false

  "$dotnet_command" publish \
    src/AstronomyCloud.Sync.Gui/AstronomyCloud.Sync.Gui.csproj \
    --configuration "$configuration" \
    --runtime "$rid" \
    --self-contained true \
    --output "$output_root/$rid/gui" \
    -p:PublishSingleFile=true \
    -p:PublishTrimmed=false \
    -p:DebugType=None \
    -p:DebugSymbols=false
done

if [[ -n "${MACOS_CODESIGN_IDENTITY:-}" ]]; then
  if ! command -v codesign >/dev/null 2>&1; then
    echo "codesign is required when MACOS_CODESIGN_IDENTITY is set." >&2
    exit 1
  fi
  for rid in osx-x64 osx-arm64; do
    codesign --force --options runtime --timestamp \
      --sign "$MACOS_CODESIGN_IDENTITY" \
      "$output_root/$rid/cli/astronomy-cloud-sync"
    codesign --force --options runtime --timestamp \
      --sign "$MACOS_CODESIGN_IDENTITY" \
      "$output_root/$rid/gui/AstronomyCloud.Sync"
  done
fi
