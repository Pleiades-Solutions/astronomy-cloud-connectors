from __future__ import annotations

import os

from .client import AstronomyCloudClient
from .models import ConnectionType


def _jupyter_server_extension_points() -> list[dict[str, str]]:
    return [{"module": "astronomy_cloud.jupyter_server"}]


def _load_jupyter_server_extension(server_app: object) -> None:
    try:
        from jupyter_server.base.handlers import APIHandler
        from jupyter_server.utils import url_path_join
        from tornado import web
    except ImportError as error:
        raise RuntimeError(
            "Install Astronomy Cloud with the 'jupyter' extra.",
        ) from error

    class AstronomyCloudStatusHandler(APIHandler):
        @web.authenticated
        def get(self) -> None:
            with AstronomyCloudClient(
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
            ) as client:
                status = client.transfer_status()
                paired = client.has_credentials()
            self.finish(
                {
                    "paired": paired,
                    "transfers": {
                        "pending": status.pending,
                        "active": status.active,
                        "retrying": status.retrying,
                        "completed": status.completed,
                        "failed": status.failed,
                        "superseded": status.superseded,
                    },
                },
            )

    base_url = getattr(server_app, "web_app").settings.get("base_url", "/")
    route = url_path_join(base_url, "astronomy-cloud", "status")
    getattr(server_app, "web_app").add_handlers(
        ".*$",
        [(route, AstronomyCloudStatusHandler)],
    )
    getattr(server_app, "log").info("Astronomy Cloud Jupyter extension loaded")


load_jupyter_server_extension = _load_jupyter_server_extension
