#!/usr/bin/env python3
from __future__ import annotations

import argparse
import base64
import hashlib
import json
import re
import shutil
import subprocess
import tempfile
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from urllib.parse import quote, urlparse


REPOSITORY = "Pleiades-Solutions/astronomy-cloud-connectors"
TRUSTED_UPDATE_KEY_DER_SHA256 = (
    "f809edca2668f935bcf2bfb075ea78477e580b6e08b38a717a6ac8a6a39c8395"
)


@dataclass(frozen=True)
class DownloadSpec:
    identifier: str
    connector: str
    kind: str
    platform: str
    architecture: str
    file_format: str
    file_name: str
    runtime_identifier: str | None
    native_verification_type: str | None
    evidence_suffix: str | None


def parse_arguments() -> argparse.Namespace:
    parser = argparse.ArgumentParser()
    parser.add_argument("--input-directory", required=True, type=Path)
    parser.add_argument("--version", required=True)
    parser.add_argument("--update-private-key", required=True, type=Path)
    parser.add_argument(
        "--update-public-key",
        default=Path("packaging/trust/connector-update-public-key.pem"),
        type=Path,
    )
    parser.add_argument("--base-url")
    parser.add_argument("--cosign", default="cosign")
    parser.add_argument("--openssl", default="openssl")
    parser.add_argument("--sigstore-identity", required=True)
    parser.add_argument(
        "--sigstore-oidc-issuer",
        default="https://token.actions.githubusercontent.com",
    )
    return parser.parse_args()


def run(
    arguments: list[str],
    *,
    input_bytes: bytes | None = None,
    capture: bool = False,
) -> bytes:
    completed = subprocess.run(
        arguments,
        input=input_bytes,
        check=True,
        stdout=subprocess.PIPE if capture else None,
        stderr=subprocess.PIPE if capture else None,
    )
    return completed.stdout if capture else b""


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        while chunk := stream.read(1024 * 1024):
            digest.update(chunk)
    return digest.hexdigest()


def write_json(path: Path, value: object, *, compact: bool = False) -> bytes:
    if compact:
        content = json.dumps(
            value,
            ensure_ascii=False,
            separators=(",", ":"),
        ).encode("utf-8")
    else:
        content = (
            json.dumps(value, ensure_ascii=False, indent=2) + "\n"
        ).encode("utf-8")
    path.write_bytes(content)
    return content


def validate_version(value: str) -> None:
    if not re.fullmatch(r"\d+\.\d+\.\d+", value):
        raise ValueError("Version must be a three-part numeric version.")


def validate_base_url(value: str, version: str) -> str:
    expected = (
        f"https://github.com/{REPOSITORY}/releases/download/v{version}"
    )
    normalized = value.rstrip("/")
    parsed = urlparse(normalized)
    if (
        parsed.scheme != "https"
        or parsed.netloc != "github.com"
        or normalized != expected
    ):
        raise ValueError(f"Release base URL must be exactly {expected}.")
    return normalized


def require_file(root: Path, name: str) -> Path:
    path = root / name
    if not path.is_file() or path.stat().st_size == 0:
        raise FileNotFoundError(f"Required release artifact is missing: {name}")
    if "unsigned-local" in name:
        raise ValueError(f"Unsigned local artifact cannot be released: {name}")
    return path


def validate_input_directory(root: Path, expected_names: set[str]) -> None:
    if not root.is_dir():
        raise FileNotFoundError(f"Release input directory does not exist: {root}")

    actual_names: set[str] = set()
    for path in root.iterdir():
        if "unsigned-local" in path.name:
            raise ValueError(
                f"Unsigned local artifact cannot be released: {path.name}"
            )
        if path.is_symlink() or not path.is_file():
            raise ValueError(
                f"Release input must contain only regular files: {path.name}"
            )
        actual_names.add(path.name)

    missing = sorted(expected_names - actual_names)
    unexpected = sorted(actual_names - expected_names)
    if missing or unexpected:
        details: list[str] = []
        if missing:
            details.append(f"missing: {', '.join(missing)}")
        if unexpected:
            details.append(f"unexpected: {', '.join(unexpected)}")
        raise ValueError(
            "Release input does not match the exact artifact allowlist ("
            + "; ".join(details)
            + ")."
        )


def validate_evidence(
    artifact: Path,
    evidence: Path,
    expected_architecture: str,
    expected_verification_type: str,
) -> None:
    value = json.loads(evidence.read_text(encoding="utf-8-sig"))
    if (
        value.get("schemaVersion") != 1
        or value.get("artifact") != artifact.name
        or value.get("sha256") != sha256(artifact)
        or value.get("signed") is not True
        or value.get("verified") is not True
        or value.get("architecture") != expected_architecture
    ):
        raise ValueError(f"Native signature evidence is invalid: {evidence.name}")
    if expected_verification_type == "authenticode":
        if (
            value.get("signatureType") != "Authenticode"
            or not value.get("certificateSubject")
            or not value.get("certificateThumbprint")
            or not value.get("timestampSubject")
        ):
            raise ValueError(
                f"Authenticode evidence is incomplete: {evidence.name}"
            )
    elif expected_verification_type == "authenticode-assemblies":
        if (
            value.get("signatureType") != "Authenticode"
            or value.get("signedAssemblies") is not True
        ):
            raise ValueError(
                f"Plugin Authenticode evidence is incomplete: {evidence.name}"
            )
    elif expected_verification_type == "developer-id-notarization":
        if (
            value.get("signatureType") != "Developer ID"
            or value.get("notarized") is not True
            or value.get("stapled") is not True
            or value.get("teamIdentifier") != "5E2CNR9H47"
            or value.get("certificateIdentity")
            != "Developer ID Application: Thibaut Rey (5E2CNR9H47)"
        ):
            raise ValueError(
                f"Developer ID evidence is incomplete: {evidence.name}"
            )
    else:
        raise ValueError(
            f"Unsupported native verification type: {expected_verification_type}"
        )


def validate_public_key(
    openssl: str,
    public_key: Path,
    private_key: Path,
) -> str:
    if not public_key.is_file() or not private_key.is_file():
        raise FileNotFoundError("Update signing keys are unavailable.")
    public_der = run(
        [
            openssl,
            "pkey",
            "-pubin",
            "-in",
            str(public_key),
            "-outform",
            "DER",
        ],
        capture=True,
    )
    derived_public_der = run(
        [
            openssl,
            "pkey",
            "-in",
            str(private_key),
            "-pubout",
            "-outform",
            "DER",
        ],
        capture=True,
    )
    fingerprint = hashlib.sha256(public_der).hexdigest()
    if fingerprint != TRUSTED_UPDATE_KEY_DER_SHA256:
        raise ValueError("The committed update public key fingerprint is unexpected.")
    if not hashlib.sha256(derived_public_der).digest() == hashlib.sha256(
        public_der
    ).digest():
        raise ValueError("The update private key does not match the trusted public key.")
    key_details = run(
        [openssl, "pkey", "-in", str(private_key), "-text", "-noout"],
        capture=True,
    ).decode("utf-8", errors="replace")
    if "prime256v1" not in key_details and "P-256" not in key_details:
        raise ValueError("The update signing key must use ECDSA P-256.")
    return fingerprint


def sign_update_manifest(
    openssl: str,
    private_key: Path,
    public_key: Path,
    payload: bytes,
) -> bytes:
    with tempfile.TemporaryDirectory(prefix="astronomy-cloud-update-") as temporary:
        root = Path(temporary)
        payload_path = root / "payload.json"
        signature_path = root / "signature.der"
        payload_path.write_bytes(payload)
        run(
            [
                openssl,
                "dgst",
                "-sha256",
                "-sign",
                str(private_key),
                "-out",
                str(signature_path),
                str(payload_path),
            ]
        )
        run(
            [
                openssl,
                "dgst",
                "-sha256",
                "-verify",
                str(public_key),
                "-signature",
                str(signature_path),
                str(payload_path),
            ]
        )
        return signature_path.read_bytes()


def sigstore_verify(
    cosign: str,
    artifact: Path,
    bundle: Path,
    identity: str,
    oidc_issuer: str,
) -> None:
    run(
        [
            cosign,
            "verify-blob",
            "--bundle",
            str(bundle),
            "--certificate-identity",
            identity,
            "--certificate-oidc-issuer",
            oidc_issuer,
            str(artifact),
        ]
    )


def sigstore_sign_and_verify(
    cosign: str,
    artifact: Path,
    identity: str,
    oidc_issuer: str,
) -> Path:
    bundle = artifact.with_name(f"{artifact.name}.sigstore.json")
    if not bundle.exists():
        run(
            [
                cosign,
                "sign-blob",
                "--yes",
                "--bundle",
                str(bundle),
                str(artifact),
            ]
        )
    sigstore_verify(
        cosign,
        artifact,
        bundle,
        identity,
        oidc_issuer,
    )
    return bundle


def create_publish_directory(root: Path, payloads: set[Path]) -> Path:
    publish = root / "publish"
    if publish.exists() or publish.is_symlink():
        raise ValueError("The release publish directory must not already exist.")

    payload_names = [path.name for path in payloads]
    if len(payload_names) != len(set(payload_names)):
        raise ValueError("Release payload file names must be unique.")

    temporary = Path(tempfile.mkdtemp(prefix=".publish-", dir=root))
    try:
        for source in sorted(payloads, key=lambda item: item.name):
            if (
                source.parent != root
                or source.is_symlink()
                or not source.is_file()
                or source.stat().st_size == 0
            ):
                raise ValueError(
                    f"Release payload is not a regular root file: {source.name}"
                )
            destination = temporary / source.name
            shutil.copy2(source, destination)
            if sha256(destination) != sha256(source):
                raise ValueError(
                    f"Release payload changed while being copied: {source.name}"
                )
        temporary.replace(publish)
    finally:
        if temporary.exists():
            shutil.rmtree(temporary)
    return publish


def main() -> int:
    arguments = parse_arguments()
    validate_version(arguments.version)
    root = arguments.input_directory.resolve()
    version = arguments.version
    base_url = validate_base_url(
        arguments.base_url
        or f"https://github.com/{REPOSITORY}/releases/download/v{version}",
        version,
    )
    specs = [
        DownloadSpec(
            "desktop-windows-x64",
            "SYNC_AGENT",
            "desktop-installer",
            "windows",
            "x64",
            "msi",
            f"astronomy-cloud-sync-{version}-win-x64.msi",
            "win-x64",
            "authenticode",
            ".authenticode.json",
        ),
        DownloadSpec(
            "desktop-macos-x64",
            "SYNC_AGENT",
            "desktop-installer",
            "macos",
            "x64",
            "dmg",
            f"astronomy-cloud-sync-{version}-osx-x64.dmg",
            "osx-x64",
            "developer-id-notarization",
            ".notarization.json",
        ),
        DownloadSpec(
            "desktop-macos-arm64",
            "SYNC_AGENT",
            "desktop-installer",
            "macos",
            "arm64",
            "dmg",
            f"astronomy-cloud-sync-{version}-osx-arm64.dmg",
            "osx-arm64",
            "developer-id-notarization",
            ".notarization.json",
        ),
        DownloadSpec(
            "desktop-linux-x64",
            "SYNC_AGENT",
            "desktop-installer",
            "linux",
            "x64",
            "deb",
            f"astronomy-cloud-sync_{version}_amd64.deb",
            "linux-x64",
            None,
            None,
        ),
        DownloadSpec(
            "desktop-linux-arm64",
            "SYNC_AGENT",
            "desktop-installer",
            "linux",
            "arm64",
            "deb",
            f"astronomy-cloud-sync_{version}_arm64.deb",
            "linux-arm64",
            None,
            None,
        ),
        DownloadSpec(
            "nina-plugin-windows-x64",
            "NINA_PLUGIN",
            "nina-plugin",
            "windows",
            "x64",
            "zip",
            f"AstronomyCloud.NinaPlugin-{version}.0.zip",
            None,
            "authenticode-assemblies",
            ".authenticode.json",
        ),
    ]
    expected_input_names = {
        "nina-plugin-manifest.json",
        "docker-release.json",
    }
    for spec in specs:
        expected_input_names.add(spec.file_name)
        expected_input_names.add(f"{spec.file_name}.sha256")
        if spec.evidence_suffix is not None:
            expected_input_names.add(f"{spec.file_name}{spec.evidence_suffix}")
        if spec.file_format == "deb":
            expected_input_names.add(f"{spec.file_name}.sigstore.json")
    validate_input_directory(root, expected_input_names)

    public_key_source = arguments.update_public_key.resolve()
    private_key = arguments.update_private_key.resolve()
    public_key_fingerprint = validate_public_key(
        arguments.openssl,
        public_key_source,
        private_key,
    )
    public_key = root / "connector-update-public-key.pem"
    public_key.write_bytes(public_key_source.read_bytes())

    published_at = (
        datetime.now(timezone.utc)
        .replace(microsecond=0)
        .isoformat()
        .replace("+00:00", "Z")
    )
    downloads: list[dict[str, object]] = []
    update_artifacts: list[dict[str, object]] = []
    release_payloads: set[Path] = {public_key}
    for spec in specs:
        artifact = require_file(root, spec.file_name)
        artifact_hash = sha256(artifact)
        checksum = artifact.with_name(f"{artifact.name}.sha256")
        checksum.write_text(
            f"{artifact_hash}  {artifact.name}\n",
            encoding="utf-8",
        )
        release_payloads.add(artifact)
        release_payloads.add(checksum)
        evidence_value: dict[str, str] | None = None
        if spec.evidence_suffix is not None:
            evidence = require_file(root, f"{artifact.name}{spec.evidence_suffix}")
            validate_evidence(
                artifact,
                evidence,
                spec.architecture,
                spec.native_verification_type or "",
            )
            release_payloads.add(evidence)
            evidence_value = {
                "type": spec.native_verification_type or "",
                "evidenceFileName": evidence.name,
                "evidenceUrl": f"{base_url}/{quote(evidence.name)}",
            }
        bundle_name = f"{artifact.name}.sigstore.json"
        downloads.append(
            {
                "id": spec.identifier,
                "connector": spec.connector,
                "kind": spec.kind,
                "platform": spec.platform,
                "architecture": spec.architecture,
                "format": spec.file_format,
                "fileName": artifact.name,
                "url": f"{base_url}/{quote(artifact.name)}",
                "byteSize": artifact.stat().st_size,
                "sha256": artifact_hash,
                "verified": True,
                "signature": {
                    "type": "sigstore-bundle",
                    "bundleFileName": bundle_name,
                    "bundleUrl": f"{base_url}/{quote(bundle_name)}",
                },
                "nativeVerification": evidence_value,
            }
        )
        if spec.runtime_identifier is not None:
            update_artifacts.append(
                {
                    "rid": spec.runtime_identifier,
                    "url": f"{base_url}/{quote(artifact.name)}",
                    "sha256": artifact_hash,
                    "byteSize": artifact.stat().st_size,
                }
            )

    nina_manifest = require_file(root, "nina-plugin-manifest.json")
    nina_value = json.loads(nina_manifest.read_text(encoding="utf-8-sig"))
    nina_download = next(
        download
        for download in downloads
        if download["id"] == "nina-plugin-windows-x64"
    )
    installer = nina_value.get("Installer", {})
    if (
        installer.get("URL") != nina_download["url"]
        or installer.get("Checksum", "").lower() != nina_download["sha256"]
        or installer.get("ChecksumType") != "SHA256"
    ):
        raise ValueError("The N.I.N.A. marketplace manifest does not match its archive.")
    release_payloads.add(nina_manifest)

    docker_metadata = require_file(root, "docker-release.json")
    docker_value = json.loads(docker_metadata.read_text(encoding="utf-8"))
    if (
        docker_value.get("image")
        != "ghcr.io/pleiades-solutions/astronomy-cloud-connectors"
        or not re.fullmatch(r"sha256:[0-9a-f]{64}", docker_value.get("digest", ""))
        or docker_value.get("verified") is not True
        or docker_value.get("signature", {}).get("type") != "sigstore"
    ):
        raise ValueError("Docker release metadata is incomplete or unverified.")
    release_payloads.add(docker_metadata)

    update_payload_value = {
        "version": version,
        "publishedAt": published_at,
        "artifacts": update_artifacts,
    }
    update_payload = json.dumps(
        update_payload_value,
        ensure_ascii=False,
        separators=(",", ":"),
    ).encode("utf-8")
    update_signature = sign_update_manifest(
        arguments.openssl,
        private_key,
        public_key,
        update_payload,
    )
    update_manifest = root / "update-manifest.json"
    write_json(
        update_manifest,
        {
            "payload": base64.b64encode(update_payload).decode("ascii"),
            "signature": base64.b64encode(update_signature).decode("ascii"),
        },
    )
    release_payloads.add(update_manifest)

    release_manifest = root / "release-manifest.json"
    write_json(
        release_manifest,
        {
            "schemaVersion": 1,
            "version": version,
            "publishedAt": published_at,
            "updateManifest": {
                "fileName": update_manifest.name,
                "url": f"{base_url}/{update_manifest.name}",
                "signatureType": "ECDSA_P256_SHA256",
            },
            "updatePublicKey": {
                "fileName": public_key.name,
                "url": f"{base_url}/{public_key.name}",
                "sha256": sha256(public_key),
                "derSha256": public_key_fingerprint,
            },
            "downloads": downloads,
            "containers": [
                {
                    "id": "sync-agent-docker",
                    "image": docker_value["image"],
                    "digest": docker_value["digest"],
                    "platforms": docker_value["platforms"],
                    "verified": True,
                    "signature": docker_value["signature"],
                }
            ],
        },
    )
    release_payloads.add(release_manifest)

    checksum_manifest = root / "SHA256SUMS"
    checksum_manifest.write_text(
        "".join(
            f"{sha256(path)}  {path.name}\n"
            for path in sorted(release_payloads, key=lambda item: item.name)
        ),
        encoding="utf-8",
    )
    release_payloads.add(checksum_manifest)

    release_bundles: set[Path] = set()
    for artifact in sorted(release_payloads, key=lambda item: item.name):
        release_bundles.add(sigstore_sign_and_verify(
            arguments.cosign,
            artifact,
            arguments.sigstore_identity,
            arguments.sigstore_oidc_issuer,
        ))

    publish_payloads = release_payloads | release_bundles
    publish = create_publish_directory(root, publish_payloads)

    print(f"Release manifest: {release_manifest}")
    print(f"Signed update manifest: {update_manifest}")
    print(f"Verified release payloads: {len(release_payloads)}")
    print(f"Publish directory: {publish}")
    print(f"Publishable release assets: {len(publish_payloads)}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
