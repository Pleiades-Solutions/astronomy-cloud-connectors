from __future__ import annotations

import importlib
import subprocess
import sys

import sirilpy as s


_CONNECTOR_SPEC = (
    "astronomy-cloud @ https://github.com/Pleiades-Solutions/"
    "astronomy-cloud-connectors/archive/refs/tags/v0.1.1.tar.gz"
    "#subdirectory=python"
)


if not s.check_module_version(">=1.0.0"):
    print("Astronomy Cloud requires Siril 1.4 or newer.")
    raise SystemExit(1)


def _ensure_astronomy_cloud() -> None:
    try:
        import astronomy_cloud.integrations.siril  # noqa: F401

        return
    except ModuleNotFoundError:
        pass

    print("Installing the Astronomy Cloud connector...")
    subprocess.run(
        [
            sys.executable,
            "-m",
            "pip",
            "install",
            "--disable-pip-version-check",
            _CONNECTOR_SPEC,
        ],
        check=True,
    )
    importlib.invalidate_caches()


def main() -> int:
    interface = s.SirilInterface()
    interface.connect()
    try:
        _ensure_astronomy_cloud()
        from astronomy_cloud.integrations.siril import upload_finished_sequence

        results = upload_finished_sequence(interface)
        interface.log(
            f"Astronomy Cloud: {len(results)} sequence file(s) uploaded.",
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
