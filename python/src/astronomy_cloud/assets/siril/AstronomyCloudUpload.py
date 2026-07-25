from __future__ import annotations

import sys

import sirilpy as s


if not s.check_module_version(">=1.0.0"):
    print("Astronomy Cloud requires Siril 1.4 or newer.")
    raise SystemExit(1)

s.ensure_installed("astronomy-cloud")


def main() -> int:
    from astronomy_cloud.integrations.siril import upload_active_image

    interface = s.SirilInterface()
    interface.connect()
    try:
        upload_active_image(interface)
        interface.log("Astronomy Cloud: saved image uploaded.", s.LogColor.GREEN)
        return 0
    except Exception as error:
        interface.log(f"Astronomy Cloud: {error}", s.LogColor.RED)
        return 1
    finally:
        interface.disconnect()


if __name__ == "__main__":
    sys.exit(main())
