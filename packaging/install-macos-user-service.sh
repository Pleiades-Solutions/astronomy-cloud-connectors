#!/usr/bin/env bash
set -euo pipefail

if [[ "$(uname -s)" != "Darwin" || "$(id -u)" == "0" ]]; then
  echo "Run this command as the paired macOS desktop user." >&2
  exit 1
fi

state_directory="$HOME/Library/Application Support/AstronomyCloud/Sync"
configuration="$state_directory/configuration.json"
pairing_marker="$state_directory/paired"
template="/Applications/Astronomy Cloud Sync.app/Contents/Resources/com.astronomy.cloud.sync.plist"
destination="$HOME/Library/LaunchAgents/com.astronomy.cloud.sync.plist"
domain="gui/$(id -u)"
service="$domain/com.astronomy.cloud.sync"

if [[ ! -s "$configuration" || ! -s "$pairing_marker" ]]; then
  echo "Configure and pair Astronomy Cloud Sync before enabling background sync." >&2
  exit 1
fi

if [[ ! -x "/usr/local/bin/astronomy-cloud-sync" || ! -f "$template" ]]; then
  echo "Astronomy Cloud Sync is not fully installed." >&2
  exit 1
fi

mkdir -p "$HOME/Library/LaunchAgents"
cp "$template" "$destination"
chmod 600 "$destination"
launchctl bootout "$service" >/dev/null 2>&1 || true
launchctl enable "$service"
launchctl bootstrap "$domain" "$destination"
launchctl kickstart -k "$service"
echo "Astronomy Cloud background sync is enabled and running."
