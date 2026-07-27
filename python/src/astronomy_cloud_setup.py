from __future__ import annotations

import hashlib
import hmac
import re
import sys
from pathlib import Path


def _verify_packaged_executable() -> None:
    if not getattr(sys, "frozen", False):
        return
    if sys.argv[1:] == ["--connector-cli", "--version"]:
        return

    executable = Path(sys.executable)
    checksum_path = Path(f"{executable}.sha256")
    try:
        checksum_text = checksum_path.read_text(encoding="utf-8")
        expected = checksum_text.split(maxsplit=1)[0].lower()
    except (OSError, IndexError):
        raise SystemExit(
            "Astronomy Cloud stopped because its integrity file is missing. "
            "Reinstall the signed Astronomy Cloud application."
        ) from None

    if re.fullmatch(r"[0-9a-f]{64}", expected) is None:
        raise SystemExit(
            "Astronomy Cloud stopped because its integrity file is invalid. "
            "Reinstall the signed Astronomy Cloud application."
        )

    digest = hashlib.sha256()
    try:
        with executable.open("rb") as stream:
            for chunk in iter(lambda: stream.read(1024 * 1024), b""):
                digest.update(chunk)
    except OSError:
        raise SystemExit(
            "Astronomy Cloud could not verify its installation. "
            "Reinstall the signed Astronomy Cloud application."
        ) from None

    if not hmac.compare_digest(digest.hexdigest(), expected):
        raise SystemExit(
            "Astronomy Cloud stopped because its installation was modified. "
            "Reinstall the signed Astronomy Cloud application."
        )


_verify_packaged_executable()

from astronomy_cloud.installer import main  # noqa: E402


if __name__ == "__main__":
    raise SystemExit(main())
