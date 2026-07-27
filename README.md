# Astronomy Cloud Connectors

[![Latest beta](https://img.shields.io/badge/latest_beta-v0.2.4-6f42c1)](https://github.com/Pleiades-Solutions/astronomy-cloud-connectors/releases/tag/v0.2.4)
[![License: MPL 2.0](https://img.shields.io/badge/license-MPL--2.0-blue)](LICENSE)

Astronomy Cloud Connectors automatically send completed astronomy images from
your computer or capture software to [Astronomy Cloud](https://cloud.astronomy.store).
Uploads are resumable and additive: local files are never deleted, and an
interrupted transfer continues when the computer or application starts again.

For most users, **Astronomy Cloud Sync** is the recommended option. Its desktop
installer guides you through browser pairing, folder selection, background
synchronization, and the automatic setup of supported astronomy applications
detected on the computer.

## Download the latest connectors

The current public beta is **v0.2.4**.

| Connector | System | Direct download |
| --- | --- | --- |
| Astronomy Cloud Sync | Windows 10/11 · x64 | [Download the signed MSI](https://github.com/Pleiades-Solutions/astronomy-cloud-connectors/releases/download/v0.2.4/astronomy-cloud-sync-0.2.4-win-x64.msi) |
| Astronomy Cloud Sync | macOS · Apple silicon | [Download the signed and notarized DMG](https://github.com/Pleiades-Solutions/astronomy-cloud-connectors/releases/download/v0.2.4/astronomy-cloud-sync-0.2.4-osx-arm64.dmg) |
| Astronomy Cloud Sync | macOS · Intel | [Download the signed and notarized DMG](https://github.com/Pleiades-Solutions/astronomy-cloud-connectors/releases/download/v0.2.4/astronomy-cloud-sync-0.2.4-osx-x64.dmg) |
| Astronomy Cloud Sync | Linux · x64 | [Download the DEB package](https://github.com/Pleiades-Solutions/astronomy-cloud-connectors/releases/download/v0.2.4/astronomy-cloud-sync_0.2.4_amd64.deb) |
| Astronomy Cloud Sync | Linux · ARM64 | [Download the DEB package](https://github.com/Pleiades-Solutions/astronomy-cloud-connectors/releases/download/v0.2.4/astronomy-cloud-sync_0.2.4_arm64.deb) |
| Astronomy Cloud for N.I.N.A. | Windows · N.I.N.A. 3.2+ | [Download the signed plugin](https://github.com/Pleiades-Solutions/astronomy-cloud-connectors/releases/download/v0.2.4/AstronomyCloud.NinaPlugin-0.2.4.0.zip) |

[View the complete v0.2.4 release](https://github.com/Pleiades-Solutions/astronomy-cloud-connectors/releases/tag/v0.2.4),
including checksums, signature bundles, manifests, and native-signing evidence.

## What is included

- **Desktop sync agent** for Windows, macOS, and Linux, with a graphical setup
  experience and a background service.
- **N.I.N.A. plugin** that queues each saved exposure without blocking the
  imaging sequence and resumes pending uploads on the next launch.
- **Command-line interface** for headless computers, observatories, automation,
  Ekos/KStars post-capture hooks, and advanced workflows.
- **Docker image** for NAS, servers, and x64/ARM64 observatory installations:
  `ghcr.io/pleiades-solutions/astronomy-cloud-connectors:v0.2.4`.
- **Python tools and integration helpers** for PixInsight, Siril, Astropy,
  Jupyter, SAOImage DS9, and CARTA.

All connectors share the same transfer engine: SHA-256 integrity checks,
resumable multipart uploads, retry handling, bandwidth limits, secure local
credential storage, and import deduplication.

## How it works

1. Install Astronomy Cloud Sync or the connector for your capture software.
2. Pair it with your Astronomy Cloud account in the browser.
3. Choose the folder containing your astronomical images.
4. Keep imaging normally. New or modified files are uploaded in the background.

Astronomy Cloud uses available acquisition metadata to organize imports by
target and astronomical night. Ambiguous files remain in the Cloud import inbox
for review. Synchronization never propagates local or Cloud deletions.

## Security and release integrity

Windows packages and plugin assemblies are signed by **Pleiades Solutions**.
macOS applications are signed with Developer ID, notarized by Apple, and
stapled. Release artifacts also include SHA-256 checksums and Sigstore bundles.
Only artifacts produced by the hardened release workflow are published.

## License

Astronomy Cloud Connectors are distributed under the
[Mozilla Public License 2.0](LICENSE).
