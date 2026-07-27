from __future__ import annotations

import argparse
import hashlib
import os
import sys
from pathlib import Path, PurePosixPath
from typing import Mapping, Protocol

from ..transfers import assert_unlinked_path


SOURCE_TYPE = CONNECTION_TYPE = "CARTA_PLUGIN"
_OFFICIAL_CARTA_COMMIT = "989af8ed97238931abe5f235add37e0813bf7e0b"
_OFFICIAL_CARTA_ARCHIVE = (
    f"https://github.com/CARTAvis/carta-python/archive/{_OFFICIAL_CARTA_COMMIT}.tar.gz"
)
_OFFICIAL_CARTA_INSTALL = f'python -m pip install "carta @ {_OFFICIAL_CARTA_ARCHIVE}"'


class UploadClient(Protocol):
    def upload_file(self, path: str | os.PathLike[str], **kwargs: object) -> object: ...


class CartaSession(Protocol):
    session_id: int

    def active_frame(self) -> object: ...

    def close(self) -> None: ...


class CartaIntegrationError(RuntimeError):
    pass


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
    image_path = Path(path).expanduser()
    options = {
        key: value
        for key, value in {
            "source_key": source_key or _local_source_key(image_path),
            "relative_path": relative_path or image_path.name,
            "name": name or image_path.name,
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
        return client.upload_file(path, source_type=CONNECTION_TYPE, **options)

    from astronomy_cloud import upload_file

    return upload_file(
        path,
        connection_type=CONNECTION_TYPE,
        source_type=CONNECTION_TYPE,
        **options,
    )


def _local_source_key(path: Path) -> str:
    identity = os.path.normcase(os.path.abspath(os.fspath(path)))
    digest = hashlib.sha256(os.fsencode(identity)).hexdigest()
    return f"carta:{digest}"


def _relative_source_key(path: PurePosixPath) -> str:
    digest = hashlib.sha256(path.as_posix().encode("utf-8")).hexdigest()
    return f"carta:{digest}"


def send_active_to_astronomy_cloud(
    session: CartaSession,
    data_root: str | os.PathLike[str],
    *,
    client: UploadClient | None = None,
    source_key: str | None = None,
    target_name: str | None = None,
    project_kind: str | None = None,
    observed_at: str | None = None,
    frame_type: str | None = None,
    project_id: str | None = None,
    cloud_session_id: str | None = None,
) -> object:
    try:
        frame = session.active_frame()
        directory = str(getattr(frame, "directory"))
        file_name = str(getattr(frame, "file_name"))
    except Exception as exc:
        raise CartaIntegrationError(
            "CARTA did not provide an active file-backed frame."
        ) from exc

    relative_path = _frame_relative_path(directory, file_name)
    local_path = _map_to_local_file(data_root, relative_path)
    capture_metadata = {
        "cameraModel": None,
        "bayerPattern": None,
        "colorFormat": None,
        "exposureSeconds": None,
        "gain": None,
        "temperatureCelsius": None,
        "binning": None,
        "capturedAt": None,
        "captureSoftware": "CARTA",
    }
    sidecar_metadata = {"cartaSessionId": str(session.session_id)}

    return send_to_astronomy_cloud(
        local_path,
        client=client,
        source_key=source_key or _relative_source_key(relative_path),
        relative_path=relative_path.as_posix(),
        name=file_name,
        target_name=target_name,
        project_kind=project_kind,
        observed_at=observed_at,
        frame_type=frame_type,
        capture_metadata=capture_metadata,
        sidecar_metadata=sidecar_metadata,
        project_id=project_id,
        session_id=cloud_session_id,
    )


def connect_to_carta_session(
    frontend_url: str,
    session_id: str | int,
    *,
    controller_token_file: str | os.PathLike[str] | None = None,
    backend_token: str | None = None,
) -> CartaSession:
    try:
        from carta.session import Session
        from carta.token import BackendToken, ControllerToken
    except ImportError as exc:
        raise CartaIntegrationError(
            "The official CARTAvis Python scripting wrapper is not installed. "
            f"Install the immutable v1.2.0 source with: {_OFFICIAL_CARTA_INSTALL}. "
            "Do not install the unrelated PyPI package named 'carta'."
        ) from exc

    if controller_token_file is not None and backend_token:
        raise CartaIntegrationError(
            "Choose either CARTA controller authentication or direct-backend authentication."
        )

    try:
        if controller_token_file is not None:
            token = ControllerToken.from_file(
                str(Path(controller_token_file).expanduser())
            )
        elif backend_token:
            token = BackendToken(backend_token)
        else:
            token = None
        return Session.interact(frontend_url, session_id, token)
    except Exception as exc:
        raise CartaIntegrationError(
            "The CARTA scripting session could not be opened."
        ) from exc


def _frame_relative_path(directory: str, file_name: str) -> PurePosixPath:
    name = PurePosixPath(file_name)
    if (
        not file_name
        or name.is_absolute()
        or len(name.parts) != 1
        or name.name in {".", ".."}
    ):
        raise CartaIntegrationError(
            "The active CARTA frame is not backed by a regular file."
        )

    directory_path = PurePosixPath(directory or "/")
    parts = tuple(part for part in directory_path.parts if part not in {"", "/", "."})
    if any(part == ".." for part in parts):
        raise CartaIntegrationError(
            "The CARTA file location is outside its configured data root."
        )
    return PurePosixPath(*parts, name.name)


def _map_to_local_file(
    data_root: str | os.PathLike[str], relative_path: PurePosixPath
) -> Path:
    try:
        unresolved_root = assert_unlinked_path(data_root)
        unresolved_candidate = unresolved_root.joinpath(*relative_path.parts)
        assert_unlinked_path(unresolved_candidate)
        root = unresolved_root.resolve(strict=True)
        candidate = unresolved_candidate.resolve(strict=True)
    except (OSError, ValueError) as exc:
        raise CartaIntegrationError(
            "The CARTA data root or active file is not accessible locally."
        ) from exc

    if (
        not root.is_dir()
        or not candidate.is_file()
        or not candidate.is_relative_to(root)
    ):
        raise CartaIntegrationError(
            "The CARTA data root does not contain the active file."
        )
    return candidate


def _parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="Send a file from CARTA to Astronomy Cloud through CARTA's official Python scripting API.",
        epilog=(
            "Active-frame mode requires the official CARTAvis/carta-python "
            f"wrapper. Install it with: {_OFFICIAL_CARTA_INSTALL}. "
            "The PyPI package named 'carta' is unrelated."
        ),
    )
    parser.add_argument(
        "path", nargs="?", help="A local file, or omit it to use CARTA's active frame."
    )
    parser.add_argument("--frontend-url", default=os.environ.get("CARTA_FRONTEND_URL"))
    parser.add_argument(
        "--carta-session-id", default=os.environ.get("CARTA_SESSION_ID")
    )
    parser.add_argument("--data-root", default=os.environ.get("CARTA_DATA_ROOT"))
    parser.add_argument(
        "--controller-token-file", default=os.environ.get("CARTA_CONTROLLER_TOKEN_FILE")
    )
    parser.add_argument("--backend-token-env", default="CARTA_AUTH_TOKEN")
    parser.add_argument("--target-name")
    parser.add_argument("--project-kind")
    parser.add_argument("--observed-at")
    parser.add_argument("--frame-type")
    parser.add_argument("--project-id")
    parser.add_argument("--session-id")
    return parser


def main(argv: list[str] | None = None) -> int:
    args = _parser().parse_args(argv)
    session: CartaSession | None = None

    try:
        if args.path is not None:
            path = Path(args.path).expanduser()
            if not path.is_file():
                raise CartaIntegrationError(
                    "The selected CARTA file is not accessible locally."
                )
            send_to_astronomy_cloud(
                path,
                target_name=args.target_name,
                project_kind=args.project_kind,
                observed_at=args.observed_at,
                frame_type=args.frame_type,
                project_id=args.project_id,
                session_id=args.session_id,
            )
        else:
            if not args.frontend_url or not args.carta_session_id or not args.data_root:
                raise CartaIntegrationError(
                    "CARTA frontend URL, session ID and data root are required."
                )
            session = connect_to_carta_session(
                args.frontend_url,
                args.carta_session_id,
                controller_token_file=args.controller_token_file,
                backend_token=(
                    None
                    if args.controller_token_file
                    else os.environ.get(args.backend_token_env)
                ),
            )
            send_active_to_astronomy_cloud(
                session,
                args.data_root,
                target_name=args.target_name,
                project_kind=args.project_kind,
                observed_at=args.observed_at,
                frame_type=args.frame_type,
                project_id=args.project_id,
                cloud_session_id=args.session_id,
            )

        print("The active CARTA file was sent to Astronomy Cloud.")
        return 0
    except (CartaIntegrationError, FileNotFoundError):
        print(
            "Astronomy Cloud could not access the active CARTA file.", file=sys.stderr
        )
        return 2
    except Exception:
        print("The Astronomy Cloud upload failed.", file=sys.stderr)
        return 1
    finally:
        if session is not None:
            session.close()


if __name__ == "__main__":
    raise SystemExit(main())
