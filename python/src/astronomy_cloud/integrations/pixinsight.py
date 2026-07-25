from __future__ import annotations

import argparse
import os
import shutil
import sys
from importlib import resources
from pathlib import Path
from typing import Any, Mapping, Protocol


CONNECTION_TYPE = "PIXINSIGHT_PLUGIN"
SCRIPT_NAME = "AstronomyCloudUpload.js"


class UploadClient(Protocol):
    def upload_file(self, path: str | os.PathLike[str], **kwargs: object) -> object: ...


def install_script(destination_directory: str | os.PathLike[str]) -> Path:
    """Install the PJSR feature script in a PixInsight scripts directory."""
    destination = Path(destination_directory).expanduser()
    destination.mkdir(parents=True, exist_ok=True)
    target = destination / SCRIPT_NAME
    asset = (
        resources.files("astronomy_cloud")
        .joinpath("assets")
        .joinpath("pixinsight")
        .joinpath(SCRIPT_NAME)
    )
    with resources.as_file(asset) as source:
        shutil.copyfile(source, target)
    return target


def send_to_astronomy_cloud(
    path: str | os.PathLike[str],
    *,
    client: UploadClient | None = None,
    source_key: str | None = None,
    relative_path: str | None = None,
    name: str | None = None,
    media_type: str | None = None,
    target_name: str | None = None,
    project_kind: str | None = None,
    observed_at: str | None = None,
    frame_type: str | None = None,
    capture_metadata: Mapping[str, object] | None = None,
    sidecar_metadata: Mapping[str, object] | None = None,
    project_id: str | None = None,
    session_id: str | None = None,
) -> object:
    """Upload a PixInsight image that has already been persisted."""
    image_path = Path(path).expanduser()
    if not image_path.is_file():
        raise FileNotFoundError("The PixInsight image must be saved before upload.")

    options = {
        key: value
        for key, value in {
            "source_key": source_key,
            "relative_path": relative_path,
            "name": name,
            "media_type": media_type,
            "target_name": target_name,
            "project_kind": project_kind,
            "observed_at": observed_at,
            "frame_type": frame_type,
            "capture_metadata": dict(capture_metadata)
            if capture_metadata is not None
            else None,
            "sidecar_metadata": dict(sidecar_metadata)
            if sidecar_metadata is not None
            else None,
            "project_id": project_id,
            "session_id": session_id,
        }.items()
        if value is not None
    }
    if client is not None:
        return client.upload_file(image_path, source_type=CONNECTION_TYPE, **options)

    from astronomy_cloud import upload_file

    return upload_file(
        image_path,
        connection_type=CONNECTION_TYPE,
        source_type=CONNECTION_TYPE,
        **options,
    )


def upload_saved_image(path: str | os.PathLike[str], **metadata: Any) -> Any:
    return send_to_astronomy_cloud(path, **metadata)


def _parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="Install the PixInsight PJSR script or upload a saved image."
    )
    parser.add_argument("path", nargs="?")
    parser.add_argument(
        "--install-script",
        metavar="DIRECTORY",
        help="Install the Astronomy Cloud PJSR feature script in a PixInsight scripts directory.",
    )
    parser.add_argument("--target-name")
    parser.add_argument("--project-kind")
    parser.add_argument("--observed-at")
    parser.add_argument("--frame-type")
    parser.add_argument("--project-id")
    parser.add_argument("--session-id")
    return parser


def main(argv: list[str] | None = None) -> int:
    args = _parser().parse_args(argv)
    try:
        if args.install_script:
            if args.path is not None:
                raise RuntimeError(
                    "An image cannot be uploaded while installing the PJSR script."
                )
            install_script(args.install_script)
            print("Astronomy Cloud was installed in the PixInsight scripts directory.")
            return 0
        if args.path is None:
            raise RuntimeError("Provide a saved PixInsight image or --install-script.")
        send_to_astronomy_cloud(
            args.path,
            target_name=args.target_name,
            project_kind=args.project_kind,
            observed_at=args.observed_at,
            frame_type=args.frame_type,
            project_id=args.project_id,
            session_id=args.session_id,
        )
        print("The saved PixInsight image was sent to Astronomy Cloud.")
        return 0
    except (FileNotFoundError, RuntimeError):
        print(
            "Astronomy Cloud could not access the saved PixInsight image.",
            file=sys.stderr,
        )
        return 2
    except Exception:
        print("The Astronomy Cloud upload failed.", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
