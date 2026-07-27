#!/usr/bin/env bash
set -euo pipefail

if (($# != 2)); then
  echo "Usage: $0 PRIVATE_KEY_PEM PUBLIC_KEY_PEM" >&2
  exit 2
fi

private_key="$1"
public_key="$2"
expected_fingerprint="f809edca2668f935bcf2bfb075ea78477e580b6e08b38a717a6ac8a6a39c8395"

if [[ ! -s "$private_key" ]]; then
  echo "The ECDSA private key file is empty or unavailable." >&2
  exit 1
fi

temporary_public_key="$(mktemp)"
trap 'rm -f "$temporary_public_key"' EXIT
openssl pkey -in "$private_key" -pubout -out "$temporary_public_key"
details="$(openssl pkey -in "$private_key" -text -noout)"
if [[ "$details" != *"prime256v1"* && "$details" != *"P-256"* ]]; then
  echo "The update signing key must use ECDSA P-256." >&2
  exit 1
fi

fingerprint="$(
  openssl pkey -pubin -in "$temporary_public_key" -outform DER \
    | openssl dgst -sha256 \
    | awk '{print $NF}'
)"
if [[ "$fingerprint" != "$expected_fingerprint" ]]; then
  echo "The private key does not match the trusted update key fingerprint." >&2
  exit 1
fi

install -m 0644 "$temporary_public_key" "$public_key"
printf '%s\n' "$fingerprint"
