from __future__ import annotations

import argparse
import os
import shlex
import webbrowser
from .client import AstronomyCloudClient
from .integrations.astropy import upload_astropy
from .models import ConnectionType


def load_ipython_extension(ipython: object) -> None:
    try:
        from IPython.core.magic import (
            Magics,
            line_cell_magic,
            line_magic,
            magics_class,
        )
    except ImportError as error:
        raise RuntimeError(
            "Install Astronomy Cloud with the 'jupyter' extra.",
        ) from error

    @magics_class
    class AstronomyCloudMagics(Magics):
        def __init__(self, shell: object) -> None:
            super().__init__(shell)
            self._client = AstronomyCloudClient(
                os.environ.get(
                    "ASTRONOMY_CLOUD_URL",
                    "https://cloud.astronomy.store",
                ),
                connection_type=ConnectionType.JUPYTER_EXTENSION,
                credential_key=os.environ.get(
                    "ASTRONOMY_CLOUD_CREDENTIAL_KEY",
                    "jupyter",
                ),
                state_path=os.environ.get("ASTRONOMY_CLOUD_STATE_PATH"),
            )

        @line_magic
        def astronomy_cloud_login(self, line: str) -> None:
            no_browser = "--no-browser" in shlex.split(line)
            authorization = self._client.begin_device_authorization()
            url = (
                authorization.verification_uri_complete
                or authorization.verification_uri
            )
            print(f"Open: {url}")
            print(f"Code: {authorization.user_code}")
            if not no_browser:
                webbrowser.open(url)
            self._client.complete_device_authorization(authorization)
            print("Astronomy Cloud connector paired.")

        @line_cell_magic
        def astronomy_cloud_upload(
            self,
            line: str,
            cell: str | None = None,
        ) -> object:
            arguments = _magic_parser().parse_args(shlex.split(line))
            if cell is not None:
                value = self.shell.ev(cell)
            elif arguments.value in self.shell.user_ns:
                value = self.shell.user_ns[arguments.value]
            else:
                value = arguments.value
            result = upload_astropy(
                value,
                client=self._client,
                name=arguments.name,
                source_type=ConnectionType.JUPYTER_EXTENSION,
                source_key=arguments.source_key,
                relative_path=arguments.relative_path,
                target_name=arguments.target_name,
                project_kind=arguments.project_kind,
                observed_at=arguments.observed_at,
                frame_type=arguments.frame_type,
                project_id=arguments.project_id,
                session_id=arguments.session_id,
            )
            print(f"Uploaded asset {result.asset_id}.")
            return result

        @line_magic
        def astronomy_cloud_status(self, _line: str) -> object:
            status = self._client.transfer_status()
            print(
                f"pending={status.pending} active={status.active} "
                f"retrying={status.retrying} completed={status.completed} "
                f"failed={status.failed} superseded={status.superseded}",
            )
            return status

    magics = AstronomyCloudMagics(ipython)
    ipython.register_magics(magics)
    setattr(ipython, "_astronomy_cloud_magics", magics)


def unload_ipython_extension(ipython: object) -> None:
    magics = getattr(ipython, "_astronomy_cloud_magics", None)
    client = getattr(magics, "_client", None)
    close = getattr(client, "close", None)
    if callable(close):
        close()
    if hasattr(ipython, "_astronomy_cloud_magics"):
        delattr(ipython, "_astronomy_cloud_magics")


def _magic_parser() -> argparse.ArgumentParser:
    parser = _MagicArgumentParser(add_help=False)
    parser.add_argument("value", nargs="?", default="")
    parser.add_argument("--name")
    parser.add_argument("--source-key")
    parser.add_argument("--relative-path")
    parser.add_argument("--target-name")
    parser.add_argument("--project-kind")
    parser.add_argument("--observed-at")
    parser.add_argument("--frame-type")
    parser.add_argument("--project-id")
    parser.add_argument("--session-id")
    return parser


class _MagicArgumentParser(argparse.ArgumentParser):
    def error(self, message: str) -> None:
        try:
            from IPython.core.error import UsageError
        except ImportError as error:
            raise ValueError(message) from error
        raise UsageError(message)
