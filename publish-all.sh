#!/usr/bin/env bash
set -euo pipefail

script_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
cd "$script_root"

dotnet_command="${DOTNET_COMMAND:-dotnet}"
configuration="${CONFIGURATION:-Release}"
output_root="${OUTPUT_ROOT:-artifacts}"
version="${VERSION:-0.0.0}"
release_mode="${RELEASE_MODE:-local}"
read -r -a rids <<< "${RIDS:-win-x64 osx-x64 osx-arm64 linux-x64 linux-arm64}"

if [[ ! "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  echo "VERSION must be a three-part numeric version such as 0.1.2." >&2
  exit 1
fi

update_key_property=()
update_manifest_property=()
update_public_key_file="${UPDATE_PUBLIC_KEY_FILE:-$script_root/packaging/trust/connector-update-public-key.pem}"
if [[ -n "$update_public_key_file" ]]; then
  if [[ ! -s "$update_public_key_file" ]]; then
    echo "UPDATE_PUBLIC_KEY_FILE does not contain a public key." >&2
    exit 1
  fi
  update_key_property=(
    "-p:ConnectorUpdatePublicKeyFile=$(cd -- "$(dirname -- "$update_public_key_file")" && pwd)/$(basename -- "$update_public_key_file")"
  )
elif [[ "$release_mode" == "release" ]]; then
  echo "UPDATE_PUBLIC_KEY_FILE is required for a release build." >&2
  exit 1
fi
if [[ -n "${UPDATE_MANIFEST_URL:-}" ]]; then
  if [[ ! "$UPDATE_MANIFEST_URL" =~ ^https:// ]]; then
    echo "UPDATE_MANIFEST_URL must use HTTPS." >&2
    exit 1
  fi
  update_manifest_property=(
    "-p:ConnectorUpdateManifestUrl=$UPDATE_MANIFEST_URL"
  )
elif [[ "$release_mode" == "release" ]]; then
  echo "UPDATE_MANIFEST_URL is required for a release build." >&2
  exit 1
fi

valid_rid() {
  case "$1" in
    win-x64|osx-x64|osx-arm64|linux-x64|linux-arm64) return 0 ;;
    *) return 1 ;;
  esac
}

for rid in "${rids[@]}"; do
  if ! valid_rid "$rid"; then
    echo "Unsupported runtime identifier: $rid" >&2
    exit 1
  fi

  "$dotnet_command" publish \
    src/AstronomyCloud.Sync.Cli/AstronomyCloud.Sync.Cli.csproj \
    --configuration "$configuration" \
    --runtime "$rid" \
    --self-contained true \
    --output "$output_root/$rid/cli" \
    -p:PublishSingleFile=true \
    -p:PublishTrimmed=false \
    -p:DebugType=None \
    -p:DebugSymbols=false \
    -p:Version="$version" \
    -p:AssemblyVersion="$version.0" \
    -p:FileVersion="$version.0" \
    ${update_key_property[@]+"${update_key_property[@]}"} \
    ${update_manifest_property[@]+"${update_manifest_property[@]}"}

  "$dotnet_command" publish \
    src/AstronomyCloud.Sync.Gui/AstronomyCloud.Sync.Gui.csproj \
    --configuration "$configuration" \
    --runtime "$rid" \
    --self-contained true \
    --output "$output_root/$rid/gui" \
    -p:PublishSingleFile=true \
    -p:PublishTrimmed=false \
    -p:DebugType=None \
    -p:DebugSymbols=false \
    -p:Version="$version" \
    -p:AssemblyVersion="$version.0" \
    -p:FileVersion="$version.0" \
    ${update_key_property[@]+"${update_key_property[@]}"} \
    ${update_manifest_property[@]+"${update_manifest_property[@]}"}

  "$dotnet_command" publish \
    src/AstronomyCloud.Sync.Updater/AstronomyCloud.Sync.Updater.csproj \
    --configuration "$configuration" \
    --runtime "$rid" \
    --self-contained true \
    --output "$output_root/$rid/updater" \
    -p:PublishSingleFile=true \
    -p:PublishTrimmed=false \
    -p:DebugType=None \
    -p:DebugSymbols=false \
    -p:Version="$version" \
    -p:AssemblyVersion="$version.0" \
    -p:FileVersion="$version.0"
done
