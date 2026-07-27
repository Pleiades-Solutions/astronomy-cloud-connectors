from __future__ import annotations

import subprocess
import sys
from pathlib import Path

import sirilpy as s


_SETUP_EXECUTABLE = '__ASTRONOMY_CLOUD_SETUP_EXECUTABLE__'


if not s.check_module_version(">=1.0.0"):
    print("Astronomy Cloud requires Siril 1.4 or newer.")
    raise SystemExit(1)


def _upload(path: Path) -> None:
    result = subprocess.run(
        [
            _SETUP_EXECUTABLE,
            "--run-integration",
            "siril",
            str(path),
        ],
        check=False,
        capture_output=True,
        text=True,
    )
    if result.returncode != 0:
        detail = result.stderr.strip()
        raise RuntimeError(detail or "The Astronomy Cloud upload failed.")


def main() -> int:
    interface = s.SirilInterface()
    interface.connect()
    try:
        if not interface.is_image_loaded():
            raise RuntimeError("No image is loaded in Siril.")
        filename = interface.get_image_filename()
        if not filename:
            raise RuntimeError("The active Siril image is not saved.")
        path = Path(filename).expanduser()
        if not path.is_file():
            raise RuntimeError("The active Siril image is not saved.")
        _upload(path)
        interface.log(
            "Astronomy Cloud: saved image uploaded.",
            s.LogColor.GREEN,
        )
        return 0
    except Exception as error:
        interface.log(f"Astronomy Cloud: {error}", s.LogColor.RED)
        return 1
    finally:
        interface.disconnect()


if __name__ == "__main__":
    sys.exit(main())
