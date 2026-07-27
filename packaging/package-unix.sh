#!/usr/bin/env bash
set -euo pipefail

script_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
dotnet_root="$(cd -- "$script_root/.." && pwd)"
cd "$dotnet_root"

artifacts_root="${ARTIFACTS_ROOT:-artifacts}"
output_root="${OUTPUT_ROOT:-artifacts/installers}"
version="${VERSION:-}"
release_mode="${RELEASE_MODE:-release}"
read -r -a requested_rids <<< "${RIDS:-}"

if [[ "${1:-}" == "--allow-unsigned-local" ]]; then
  release_mode="local-unsigned"
  shift
fi
if (($# > 0)); then
  echo "Usage: $0 [--allow-unsigned-local]" >&2
  exit 2
fi
if [[ ! "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  echo "VERSION must be a three-part numeric version such as 0.1.2." >&2
  exit 1
fi
if [[ "$release_mode" != "release" && "$release_mode" != "local-unsigned" ]]; then
  echo "RELEASE_MODE must be release or local-unsigned." >&2
  exit 1
fi

mkdir -p "$output_root"
artifact_suffix=""
if [[ "$release_mode" == "local-unsigned" ]]; then
  artifact_suffix="-unsigned-local"
  echo "Creating explicitly unsigned local packages; these are not release artifacts." >&2
fi

require_command() {
  if ! command -v "$1" >/dev/null 2>&1; then
    echo "$1 is required to create this package." >&2
    exit 1
  fi
}

write_sha256() {
  local artifact="$1"
  local checksum
  if command -v sha256sum >/dev/null 2>&1; then
    checksum="$(sha256sum "$artifact" | awk '{print $1}')"
  else
    checksum="$(shasum -a 256 "$artifact" | awk '{print $1}')"
  fi
  printf '%s  %s\n' "$checksum" "$(basename -- "$artifact")" \
    > "$artifact.sha256"
}

rid_requested() {
  local wanted="$1"
  if ((${#requested_rids[@]} == 0)); then
    return 0
  fi
  local rid
  for rid in "${requested_rids[@]}"; do
    if [[ "$rid" == "$wanted" ]]; then
      return 0
    fi
  done
  return 1
}

verify_publish_output() {
  local rid="$1"
  local cli="$artifacts_root/$rid/cli/astronomy-cloud-sync"
  local gui="$artifacts_root/$rid/gui/AstronomyCloud.Sync"
  local updater="$artifacts_root/$rid/updater/AstronomyCloud.Sync.Updater"
  if [[ ! -x "$cli" || ! -x "$gui" || ! -x "$updater" ]]; then
    echo "Publish output is incomplete for $rid. Run publish-all.sh first." >&2
    exit 1
  fi
}

resolve_setup_executable() {
  if [[ -n "${SETUP_EXECUTABLE:-}" && -x "$SETUP_EXECUTABLE" ]]; then
    (
      cd -- "$(dirname -- "$SETUP_EXECUTABLE")"
      printf '%s/%s\n' "$PWD" "$(basename -- "$SETUP_EXECUTABLE")"
    )
    return 0
  fi
  if [[ "$release_mode" == "release" ]]; then
    echo "SETUP_EXECUTABLE must identify the native astronomy-cloud-setup binary." >&2
    exit 1
  fi
  echo "The unsigned local package will not include astronomy-cloud-setup." >&2
  return 1
}

verify_macos_architecture() {
  local path="$1"
  local rid="$2"
  local required_architecture
  required_architecture="$([[ "$rid" == "osx-arm64" ]] && echo arm64 || echo x86_64)"
  local architectures
  architectures="$(lipo -archs "$path")"
  if [[ " $architectures " != *" $required_architecture "* ]]; then
    echo "$(basename -- "$path") does not contain $required_architecture code for $rid." >&2
    exit 1
  fi
}

verify_linux_architecture() {
  local path="$1"
  local rid="$2"
  local description
  description="$(file "$path")"
  case "$rid" in
    linux-x64)
      if [[ "$description" != *"x86-64"* && "$description" != *"x86_64"* ]]; then
        echo "$(basename -- "$path") is not an x64 Linux executable." >&2
        exit 1
      fi
      ;;
    linux-arm64)
      if [[ "$description" != *"aarch64"* && "$description" != *"ARM64"* ]]; then
        echo "$(basename -- "$path") is not an ARM64 Linux executable." >&2
        exit 1
      fi
      ;;
  esac
}

sign_macos_file() {
  codesign \
    --force \
    --options runtime \
    --timestamp \
    --sign "$MACOS_CODESIGN_IDENTITY" \
    "$1"
}

notarize_macos_dmg() {
  local package="$1"
  local notary_arguments=()
  if [[ -n "${MACOS_NOTARY_KEYCHAIN_PROFILE:-}" ]]; then
    notary_arguments=(--keychain-profile "$MACOS_NOTARY_KEYCHAIN_PROFILE")
  else
    if [[ -z "${MACOS_NOTARY_KEY_FILE:-}"
        || -z "${MACOS_NOTARY_KEY_ID:-}"
        || -z "${MACOS_NOTARY_ISSUER_ID:-}" ]]; then
      echo "Release packaging requires a notary key file, key id and issuer id." >&2
      exit 1
    fi
    if [[ ! -s "$MACOS_NOTARY_KEY_FILE" ]]; then
      echo "MACOS_NOTARY_KEY_FILE does not contain an App Store Connect key." >&2
      exit 1
    fi
    notary_arguments=(
      --key "$MACOS_NOTARY_KEY_FILE"
      --key-id "$MACOS_NOTARY_KEY_ID"
      --issuer "$MACOS_NOTARY_ISSUER_ID"
    )
  fi

  local submission
  local submission_id
  submission="$(
    xcrun notarytool submit \
      "$package" \
      "${notary_arguments[@]}" \
      --output-format json
  )"
  submission_id="$(jq -r '.id // empty' <<< "$submission")"
  if [[ -z "$submission_id" ]]; then
    echo "Apple did not return a notarization submission id." >&2
    exit 1
  fi

  local status=""
  local attempt
  local submission_info
  for attempt in {1..180}; do
    if ! submission_info="$(
      xcrun notarytool info \
        "$submission_id" \
        "${notary_arguments[@]}" \
        --output-format json
    )"; then
      echo "Unable to read notarization status; retrying ($attempt/180)." >&2
      sleep 10
      continue
    fi
    status="$(jq -r '.status // empty' <<< "$submission_info")"
    case "$status" in
      Accepted)
        break
        ;;
      Invalid|Rejected)
        xcrun notarytool log \
          "$submission_id" \
          "${notary_arguments[@]}" >&2 || true
        echo "Apple rejected the notarization submission." >&2
        exit 1
        ;;
      "In Progress")
        echo "Notarization is still in progress ($attempt/180)." >&2
        sleep 10
        ;;
      *)
        echo "Apple returned an unexpected notarization status: $status" >&2
        exit 1
        ;;
    esac
  done
  if [[ "$status" != "Accepted" ]]; then
    echo "Apple notarization did not complete within 30 minutes." >&2
    exit 1
  fi
  xcrun stapler staple "$package"
  xcrun stapler validate "$package"
}

package_macos() (
  local rid="$1"
  verify_publish_output "$rid"
  require_command codesign
  require_command hdiutil
  require_command xcrun
  require_command file
  require_command lipo
  if [[ "$release_mode" == "release" ]]; then
    require_command jq
  fi

  if [[ "$release_mode" == "release"
      && -z "${MACOS_CODESIGN_IDENTITY:-}" ]]; then
    echo "MACOS_CODESIGN_IDENTITY is required for a release DMG." >&2
    exit 1
  fi

  local work
  work="$(mktemp -d)"
  local package=""
  local package_complete="false"
  cleanup_macos_package() {
    rm -rf "$work"
    if [[ "$package_complete" != "true" && -n "$package" ]]; then
      rm -f \
        "$package" \
        "$package.sha256" \
        "$package.notarization.json"
    fi
  }
  trap cleanup_macos_package EXIT
  local app="$work/Astronomy Cloud Sync.app/Contents"
  local dmg_root="$work/dmg"
  mkdir -p \
    "$app/MacOS" \
    "$app/Resources/connectors/setup" \
    "$app/Resources/bin" \
    "$dmg_root"
  cp -R "$artifacts_root/$rid/gui/." "$app/MacOS/"
  cp "$artifacts_root/$rid/cli/astronomy-cloud-sync" "$app/Resources/bin/"
  cp "$artifacts_root/$rid/updater/AstronomyCloud.Sync.Updater" \
    "$app/Resources/bin/"
  cp packaging/install-macos-user-service.sh \
    "$app/Resources/bin/astronomy-cloud-sync-enable-background"
  cp packaging/com.astronomy.cloud.sync.plist "$app/Resources/"
  cp packaging/macos/Info.plist "$app/"
  cp LICENSE "$app/Resources/LICENSE"
  local setup_executable=""
  if [[ "$release_mode" == "release" ]]; then
    setup_executable="$(resolve_setup_executable)"
  else
    setup_executable="$(resolve_setup_executable)" || setup_executable=""
  fi
  if [[ -n "$setup_executable" ]]; then
    verify_macos_architecture "$setup_executable" "$rid"
    cp "$setup_executable" \
      "$app/Resources/connectors/setup/astronomy-cloud-setup"
    chmod 755 "$app/Resources/connectors/setup/astronomy-cloud-setup"
  fi
  /usr/libexec/PlistBuddy \
    -c "Set :CFBundleShortVersionString $version" \
    "$app/Info.plist"
  /usr/libexec/PlistBuddy \
    -c "Set :CFBundleVersion $version" \
    "$app/Info.plist"
  chmod 755 \
    "$app/MacOS/AstronomyCloud.Sync" \
    "$app/Resources/bin/astronomy-cloud-sync" \
    "$app/Resources/bin/AstronomyCloud.Sync.Updater" \
    "$app/Resources/bin/astronomy-cloud-sync-enable-background"
  verify_macos_architecture "$app/MacOS/AstronomyCloud.Sync" "$rid"
  verify_macos_architecture "$app/Resources/bin/astronomy-cloud-sync" "$rid"
  verify_macos_architecture \
    "$app/Resources/bin/AstronomyCloud.Sync.Updater" \
    "$rid"

  if [[ "$release_mode" == "release" ]]; then
    while IFS= read -r -d '' candidate; do
      if file "$candidate" | grep -q "Mach-O"; then
        sign_macos_file "$candidate"
      fi
    done < <(find "$app" -type f -print0)
  fi
  if [[ -n "$setup_executable" ]]; then
    write_sha256 "$app/Resources/connectors/setup/astronomy-cloud-setup"
  fi
  if [[ "$release_mode" == "release" ]]; then
    sign_macos_file "$work/Astronomy Cloud Sync.app"
    codesign --verify --deep --strict --verbose=2 \
      "$work/Astronomy Cloud Sync.app"
  fi

  cp -R "$work/Astronomy Cloud Sync.app" "$dmg_root/"
  ln -s /Applications "$dmg_root/Applications"
  package="$output_root/astronomy-cloud-sync-$version-$rid$artifact_suffix.dmg"
  rm -f "$package" "$package.sha256"
  local source_kib image_size_mib
  source_kib="$(du -sk "$dmg_root" | awk '{print $1}')"
  image_size_mib="$(( (source_kib * 2 + 1023) / 1024 + 64 ))"
  hdiutil create \
    -volname "Astronomy Cloud Sync" \
    -srcfolder "$dmg_root" \
    -size "${image_size_mib}m" \
    -format UDZO \
    -ov \
    "$package"

  if [[ "$release_mode" == "release" ]]; then
    codesign \
      --force \
      --timestamp \
      --sign "$MACOS_CODESIGN_IDENTITY" \
      "$package"
    codesign --verify --strict --verbose=2 "$package"
    notarize_macos_dmg "$package"
    spctl \
      --assess \
      --type open \
      --context context:primary-signature \
      --verbose=2 \
      "$package"
    local team_identifier
    team_identifier="$(
      codesign \
        --display \
        --verbose=4 \
        "$work/Astronomy Cloud Sync.app" 2>&1 \
        | sed -n 's/^TeamIdentifier=//p' \
        | head -n 1
    )"
    if [[ -z "$team_identifier" ]]; then
      echo "The signed DMG does not expose a TeamIdentifier." >&2
      exit 1
    fi
    jq -n \
      --arg artifact "$(basename -- "$package")" \
      --arg sha256 "$(
        shasum -a 256 "$package" | awk '{print $1}'
      )" \
      --arg identity "$MACOS_CODESIGN_IDENTITY" \
      --arg teamIdentifier "$team_identifier" \
      --arg architecture "$([[ "$rid" == "osx-arm64" ]] && echo arm64 || echo x64)" \
      '{
        schemaVersion: 1,
        artifact: $artifact,
        sha256: $sha256,
        signed: true,
        verified: true,
        signatureType: "Developer ID",
        certificateIdentity: $identity,
        teamIdentifier: $teamIdentifier,
        architecture: $architecture,
        notarized: true,
        stapled: true
      }' > "$package.notarization.json"
  fi
  write_sha256 "$package"
  package_complete="true"
)

sign_linux_package() {
  local package="$1"
  require_command cosign
  if [[ -z "${SIGSTORE_CERTIFICATE_IDENTITY:-}"
      || -z "${SIGSTORE_OIDC_ISSUER:-}" ]]; then
    echo "Sigstore identity and OIDC issuer are required for a release DEB." >&2
    exit 1
  fi
  cosign sign-blob \
    --yes \
    --bundle "$package.sigstore.json" \
    "$package"
  cosign verify-blob \
    --bundle "$package.sigstore.json" \
    --certificate-identity "$SIGSTORE_CERTIFICATE_IDENTITY" \
    --certificate-oidc-issuer "$SIGSTORE_OIDC_ISSUER" \
    "$package"
}

package_debian() (
  local rid="$1"
  local architecture="$2"
  verify_publish_output "$rid"
  require_command dpkg-deb
  require_command file

  local work
  work="$(mktemp -d)"
  local package=""
  local package_complete="false"
  cleanup_debian_package() {
    rm -rf "$work"
    if [[ "$package_complete" != "true" && -n "$package" ]]; then
      rm -f \
        "$package" \
        "$package.sha256" \
        "$package.sigstore.json"
    fi
  }
  trap cleanup_debian_package EXIT
  local root="$work/astronomy-cloud-sync"
  mkdir -p \
    "$root/DEBIAN" \
    "$root/usr/bin" \
    "$root/opt/astronomy-cloud-sync" \
    "$root/opt/astronomy-cloud-sync/connectors/setup" \
    "$root/usr/lib/systemd/user" \
    "$root/usr/share/applications" \
    "$root/usr/share/doc/astronomy-cloud-sync"
  cp "$artifacts_root/$rid/cli/astronomy-cloud-sync" "$root/usr/bin/"
  cp "$artifacts_root/$rid/gui/AstronomyCloud.Sync" \
    "$root/opt/astronomy-cloud-sync/"
  cp "$artifacts_root/$rid/updater/AstronomyCloud.Sync.Updater" \
    "$root/opt/astronomy-cloud-sync/"
  local setup_executable=""
  if [[ "$release_mode" == "release" ]]; then
    setup_executable="$(resolve_setup_executable)"
  else
    setup_executable="$(resolve_setup_executable)" || setup_executable=""
  fi
  if [[ -n "$setup_executable" ]]; then
    verify_linux_architecture "$setup_executable" "$rid"
    cp "$setup_executable" \
      "$root/opt/astronomy-cloud-sync/connectors/setup/astronomy-cloud-setup"
    chmod 755 \
      "$root/opt/astronomy-cloud-sync/connectors/setup/astronomy-cloud-setup"
    write_sha256 \
      "$root/opt/astronomy-cloud-sync/connectors/setup/astronomy-cloud-setup"
  fi
  cp packaging/astronomy-cloud-sync.service "$root/usr/lib/systemd/user/"
  cp packaging/linux/astronomy-cloud-sync.desktop \
    "$root/usr/share/applications/"
  cp LICENSE "$root/usr/share/doc/astronomy-cloud-sync/copyright"
  chmod 755 \
    "$root/usr/bin/astronomy-cloud-sync" \
    "$root/opt/astronomy-cloud-sync/AstronomyCloud.Sync" \
    "$root/opt/astronomy-cloud-sync/AstronomyCloud.Sync.Updater"
  verify_linux_architecture "$root/usr/bin/astronomy-cloud-sync" "$rid"
  verify_linux_architecture \
    "$root/opt/astronomy-cloud-sync/AstronomyCloud.Sync" \
    "$rid"
  verify_linux_architecture \
    "$root/opt/astronomy-cloud-sync/AstronomyCloud.Sync.Updater" \
    "$rid"
  chmod 644 \
    "$root/usr/lib/systemd/user/astronomy-cloud-sync.service" \
    "$root/usr/share/applications/astronomy-cloud-sync.desktop"
  {
    echo "Package: astronomy-cloud-sync"
    echo "Version: $version"
    echo "Section: science"
    echo "Priority: optional"
    echo "Architecture: $architecture"
    echo "Depends: libsecret-tools"
    echo "Maintainer: Pleiades Solutions"
    echo "Homepage: https://cloud.astronomy.store/"
    echo "Description: Additive astronomy capture synchronization with Astronomy Cloud"
  } > "$root/DEBIAN/control"
  {
    echo '#!/bin/sh'
    echo 'set -e'
    echo 'if command -v update-desktop-database >/dev/null 2>&1; then'
    echo '  update-desktop-database -q /usr/share/applications || true'
    echo 'fi'
  } > "$root/DEBIAN/postinst"
  {
    echo '#!/bin/sh'
    echo 'set -e'
    echo 'if command -v update-desktop-database >/dev/null 2>&1; then'
    echo '  update-desktop-database -q /usr/share/applications || true'
    echo 'fi'
  } > "$root/DEBIAN/postrm"
  chmod 755 "$root/DEBIAN/postinst" "$root/DEBIAN/postrm"

  package="$output_root/astronomy-cloud-sync_${version}_${architecture}${artifact_suffix}.deb"
  rm -f "$package" "$package.sha256" "$package.sigstore.json"
  dpkg-deb --build --root-owner-group "$root" "$package"
  write_sha256 "$package"
  if [[ "$release_mode" == "release" ]]; then
    sign_linux_package "$package"
  fi
  package_complete="true"
)

case "$(uname -s)" in
  Darwin)
    for rid in osx-x64 osx-arm64; do
      if rid_requested "$rid"; then
        package_macos "$rid"
      fi
    done
    ;;
  Linux)
    if rid_requested linux-x64; then
      package_debian linux-x64 amd64
    fi
    if rid_requested linux-arm64; then
      package_debian linux-arm64 arm64
    fi
    ;;
  *)
    echo "Use packaging/package-windows.ps1 on Windows." >&2
    exit 1
    ;;
esac
