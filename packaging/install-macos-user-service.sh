#!/usr/bin/env bash
set -euo pipefail
PATH="/usr/bin:/bin:/usr/sbin:/sbin"
export PATH

if [[ "$(uname -s)" != "Darwin" || "$(id -u)" == "0" ]]; then
  echo "Run this command as the paired macOS desktop user." >&2
  exit 1
fi

start_service="true"
if [[ "${1:-}" == "--no-start" ]]; then
  start_service="false"
  shift
fi
if (($# != 0)); then
  echo "Usage: $(basename -- "$0") [--no-start]" >&2
  exit 2
fi

state_directory="$HOME/Library/Application Support/AstronomyCloud/Sync"
configuration="$state_directory/configuration.json"
pairing_marker="$state_directory/paired"
script_directory="$(cd -P -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
resources_directory="$(cd -P -- "$script_directory/.." && pwd)"
contents_directory="$(cd -P -- "$resources_directory/.." && pwd)"
application="$(cd -P -- "$contents_directory/.." && pwd)"
template="$resources_directory/com.astronomy.cloud.sync.plist"
executable="$resources_directory/bin/astronomy-cloud-sync"
launch_agents="$HOME/Library/LaunchAgents"
destination="$launch_agents/com.astronomy.cloud.sync.plist"
domain="gui/$(id -u)"
service="$domain/com.astronomy.cloud.sync"

assert_no_symlink_components() {
  local candidate="$1"
  while [[ "$candidate" != "/" ]]; do
    if [[ -L "$candidate" ]]; then
      echo "The background sync directory contains an unsafe symbolic link." >&2
      exit 1
    fi
    candidate="$(dirname -- "$candidate")"
  done
}

case "$application" in
  /Volumes/*|*/AppTranslocation/*)
    echo "Move Astronomy Cloud Sync to Applications and reopen it." >&2
    exit 20
    ;;
esac
if [[ "$application" != *.app ]]; then
  echo "Astronomy Cloud Sync must run from an installed application bundle." >&2
  exit 20
fi

if [[ ! -s "$configuration" || ! -s "$pairing_marker" ]]; then
  echo "Configure and pair Astronomy Cloud Sync before enabling background sync." >&2
  exit 1
fi

if [[ ! -x "$executable" || ! -f "$template" ]]; then
  echo "Astronomy Cloud Sync is not fully installed." >&2
  exit 1
fi

assert_no_symlink_components "$launch_agents"
mkdir -p "$launch_agents"
assert_no_symlink_components "$launch_agents"
if [[ -L "$destination" || -e "$destination" && ! -f "$destination" ]]; then
  echo "The existing background sync configuration is unsafe." >&2
  exit 1
fi
temporary="$(mktemp "$launch_agents/.com.astronomy.cloud.sync.XXXXXX")"
cleanup() {
  rm -f -- "$temporary"
}
trap cleanup EXIT
cp "$template" "$temporary"
chmod 600 "$temporary"
plutil -replace ProgramArguments.0 -string "$executable" "$temporary"
plutil -lint "$temporary" >/dev/null
mv -f -- "$temporary" "$destination"
trap - EXIT
launchctl bootout "$service" >/dev/null 2>&1 || true
launchctl enable "$service"
if [[ "$start_service" == "true" ]]; then
  launchctl bootstrap "$domain" "$destination"
  launchctl kickstart -k "$service"
  echo "Astronomy Cloud background sync is enabled and running."
else
  echo "Astronomy Cloud background sync is enabled and ready."
fi
