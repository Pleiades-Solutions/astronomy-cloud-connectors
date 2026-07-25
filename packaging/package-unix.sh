#!/usr/bin/env bash
set -euo pipefail

artifacts_root="${ARTIFACTS_ROOT:-artifacts}"
output_root="${OUTPUT_ROOT:-artifacts/installers}"
version="${VERSION:-1.0.0}"
mkdir -p "$output_root"

package_macos() (
  local rid="$1"
  local work
  work="$(mktemp -d)"
  trap 'rm -rf "$work"' EXIT
  local root="$work/root"
  local app="$root/Applications/Astronomy Cloud Sync.app/Contents"
  mkdir -p "$app/MacOS" "$app/Resources" "$root/usr/local/bin"
  cp -R "$artifacts_root/$rid/gui/." "$app/MacOS/"
  cp packaging/macos/Info.plist "$app/"
  cp "$artifacts_root/$rid/cli/astronomy-cloud-sync" "$root/usr/local/bin/"
  cp packaging/install-macos-user-service.sh \
    "$root/usr/local/bin/astronomy-cloud-sync-enable-background"
  cp packaging/com.astronomy.cloud.sync.plist "$app/Resources/"
  chmod 755 "$app/MacOS/AstronomyCloud.Sync" \
    "$root/usr/local/bin/astronomy-cloud-sync" \
    "$root/usr/local/bin/astronomy-cloud-sync-enable-background"
  if [[ -n "${MACOS_CODESIGN_IDENTITY:-}" ]]; then
    for library in "$app/MacOS/"*.dylib; do
      [[ -e "$library" ]] || continue
      codesign --force --options runtime --timestamp \
        --sign "$MACOS_CODESIGN_IDENTITY" \
        "$library"
    done
    codesign --force --options runtime --timestamp \
      --sign "$MACOS_CODESIGN_IDENTITY" \
      "$app/MacOS/AstronomyCloud.Sync"
    codesign --force --options runtime --timestamp \
      --sign "$MACOS_CODESIGN_IDENTITY" \
      "$root/usr/local/bin/astronomy-cloud-sync"
    codesign --force --options runtime --timestamp \
      --sign "$MACOS_CODESIGN_IDENTITY" \
      "$root/Applications/Astronomy Cloud Sync.app"
  fi
  local package="$output_root/astronomy-cloud-sync-$version-$rid.pkg"
  if [[ -n "${MACOS_INSTALLER_IDENTITY:-}" ]]; then
    pkgbuild --root "$root" \
      --identifier com.astronomy.cloud.sync \
      --version "$version" \
      --sign "$MACOS_INSTALLER_IDENTITY" \
      "$package"
  else
    pkgbuild --root "$root" \
      --identifier com.astronomy.cloud.sync \
      --version "$version" \
      "$package"
  fi
)

package_debian() (
  local rid="$1"
  local architecture="$2"
  local work
  work="$(mktemp -d)"
  trap 'rm -rf "$work"' EXIT
  local root="$work/astronomy-cloud-sync"
  mkdir -p "$root/DEBIAN" "$root/usr/bin" "$root/opt/astronomy-cloud-sync" \
    "$root/usr/lib/systemd/user"
  cp "$artifacts_root/$rid/cli/astronomy-cloud-sync" "$root/usr/bin/"
  cp "$artifacts_root/$rid/gui/AstronomyCloud.Sync" "$root/opt/astronomy-cloud-sync/"
  cp packaging/astronomy-cloud-sync.service "$root/usr/lib/systemd/user/"
  chmod 755 "$root/usr/bin/astronomy-cloud-sync" \
    "$root/opt/astronomy-cloud-sync/AstronomyCloud.Sync"
  {
    echo "Package: astronomy-cloud-sync"
    echo "Version: $version"
    echo "Section: science"
    echo "Priority: optional"
    echo "Architecture: $architecture"
    echo "Depends: libsecret-tools"
    echo "Maintainer: Pleiades Solutions"
    echo "Description: Additive astronomy capture synchronization with Astronomy Cloud"
  } > "$root/DEBIAN/control"
  {
    echo '#!/bin/sh'
    echo 'set -e'
    echo 'echo "Astronomy Cloud background sync is per-user and disabled until paired." >&2'
    echo 'echo "After pairing, enable it with: systemctl --user enable --now astronomy-cloud-sync.service" >&2'
  } > "$root/DEBIAN/postinst"
  chmod 755 "$root/DEBIAN/postinst"
  local package="$output_root/astronomy-cloud-sync_${version}_${architecture}.deb"
  dpkg-deb --build --root-owner-group "$root" "$package"
  if [[ -n "${DEB_SIGNING_KEY:-}" ]]; then
    dpkg-sig --sign builder -k "$DEB_SIGNING_KEY" "$package"
  fi
)

case "$(uname -s)" in
  Darwin)
    package_macos osx-x64
    package_macos osx-arm64
    ;;
  Linux)
    package_debian linux-x64 amd64
    package_debian linux-arm64 arm64
    ;;
  *)
    echo "Use packaging/package-windows.ps1 on Windows." >&2
    exit 1
    ;;
esac
