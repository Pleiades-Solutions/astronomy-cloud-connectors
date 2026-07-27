from __future__ import annotations

import argparse
import hashlib
import os
import sys
from pathlib import Path
from typing import Any, Iterable, Mapping, Protocol

from .._integration_assets import install_asset


CONNECTION_TYPE = "SIRIL_PLUGIN"
_SCRIPT_NAMES = (
    "AstronomyCloudUpload.py",
    "AstronomyCloudUploadSequence.py",
)


class UploadClient(Protocol):
    def upload_file(self, path: str | os.PathLike[str], **kwargs: object) -> object: ...


def install_scripts(
    destination_directory: str | os.PathLike[str],
    *,
    setup_executable: str | os.PathLike[str] | None = None,
) -> tuple[Path, ...]:
    """Install the Siril menu scripts in a configured Siril scripts directory."""
    destination = Path(destination_directory).expanduser()
    installed: list[Path] = []
    for name in _SCRIPT_NAMES:
        target = destination / name
        installed.append(
            install_asset(
                target,
                ("assets", "siril", name),
                setup_executable=setup_executable,
                syntax="python",
            )
        )
    return tuple(installed)


def upload_active_image(interface: Any | None = None) -> Any:
    """Upload the saved file backing Siril's active image."""
    sirilpy = _sirilpy()
    owns_interface = interface is None
    active_interface = interface or sirilpy.SirilInterface()
    if owns_interface:
        active_interface.connect()
    try:
        if not active_interface.is_image_loaded():
            raise RuntimeError("No image is loaded in Siril.")
        filename = active_interface.get_image_filename()
        path = _require_finished_file(filename, "The active Siril image is not saved.")
        return _upload(
            path,
            relative_path=_relative_path(path, active_interface.get_siril_wd()),
            capture_metadata=_capture_metadata(),
            sidecar_metadata={"sirilMode": "saved-image"},
        )
    finally:
        if owns_interface:
            active_interface.disconnect()


def upload_finished_sequence(interface: Any | None = None) -> tuple[Any, ...]:
    """Upload every persisted file in the explicitly selected Siril sequence."""
    sirilpy = _sirilpy()
    owns_interface = interface is None
    active_interface = interface or sirilpy.SirilInterface()
    if owns_interface:
        active_interface.connect()
    try:
        if not active_interface.is_sequence_loaded():
            raise RuntimeError("No sequence is loaded in Siril.")
        sequence = active_interface.get_seq()
        if sequence is None:
            raise RuntimeError("Siril did not return sequence metadata.")
        working_directory = active_interface.get_siril_wd()
        paths = _sequence_paths(active_interface, sequence, working_directory, sirilpy)
        metadata = {
            "sirilMode": "finished-sequence",
            "sirilSequenceFrameCount": int(sequence.number),
            "sirilSequenceType": getattr(sequence.type, "name", str(sequence.type)),
        }
        return tuple(
            _upload(
                path,
                relative_path=_relative_path(path, working_directory),
                capture_metadata=_capture_metadata(),
                sidecar_metadata=metadata,
            )
            for path in paths
        )
    finally:
        if owns_interface:
            active_interface.disconnect()


def _sequence_paths(
    interface: Any,
    sequence: Any,
    working_directory: str,
    sirilpy: Any,
) -> tuple[Path, ...]:
    sequence_type = sequence.type
    if sequence_type == sirilpy.SequenceType.SEQ_INTERNAL:
        raise RuntimeError("The active Siril sequence has not been persisted.")

    if sequence_type == sirilpy.SequenceType.SEQ_REGULAR:
        filenames = (
            interface.get_seq_frame_filename(index)
            for index in range(int(sequence.number))
        )
        return _require_finished_files(filenames)

    suffixes: tuple[str, ...]
    if sequence_type == sirilpy.SequenceType.SEQ_SER:
        suffixes = (".ser",)
    elif sequence_type == sirilpy.SequenceType.SEQ_AVI:
        suffixes = (".avi", ".mp4", ".mov", ".mkv", ".webm", ".mpg", ".mpeg")
    elif sequence_type == sirilpy.SequenceType.SEQ_FITSEQ:
        suffixes = (".fit", ".fits", ".fts", ".fit.fz", ".fits.fz")
    else:
        raise RuntimeError("Unsupported Siril sequence type.")

    root = Path(str(sequence.seqname)).expanduser()
    candidates = [root]
    if not root.is_absolute():
        candidates.append(Path(working_directory).expanduser() / root)
    for base in tuple(candidates):
        if base.suffix.lower() not in suffixes:
            candidates.extend(Path(f"{base}{suffix}") for suffix in suffixes)
    for candidate in candidates:
        if candidate.is_file():
            return (candidate,)
    raise RuntimeError("The active Siril sequence is not backed by a finished file.")


def _require_finished_files(filenames: Iterable[str | None]) -> tuple[Path, ...]:
    paths: list[Path] = []
    seen: set[Path] = set()
    for filename in filenames:
        path = _require_finished_file(
            filename,
            "The Siril sequence contains a frame that is not saved.",
        )
        if path not in seen:
            seen.add(path)
            paths.append(path)
    if not paths:
        raise RuntimeError("The active Siril sequence contains no persisted files.")
    return tuple(paths)


def _require_finished_file(filename: str | None, message: str) -> Path:
    if not filename:
        raise RuntimeError(message)
    path = Path(filename).expanduser()
    if not path.is_file():
        raise RuntimeError(message)
    return path


def _relative_path(path: Path, working_directory: str | None) -> str:
    if working_directory:
        try:
            return path.relative_to(
                Path(working_directory).expanduser().resolve()
            ).as_posix()
        except ValueError:
            pass
    return path.name


def _source_key(path: Path) -> str:
    identity = os.path.normcase(os.path.abspath(os.fspath(path)))
    digest = hashlib.sha256(os.fsencode(identity)).hexdigest()
    return f"siril:{digest}"


def _upload(
    path: Path,
    *,
    relative_path: str,
    capture_metadata: dict[str, object],
    sidecar_metadata: dict[str, object],
    client: UploadClient | None = None,
) -> Any:
    options = {
        "source_type": CONNECTION_TYPE,
        "source_key": _source_key(path),
        "relative_path": relative_path,
        "name": path.name,
        "capture_metadata": capture_metadata,
        "sidecar_metadata": sidecar_metadata,
    }
    if client is not None:
        return client.upload_file(path, **options)

    from astronomy_cloud import upload_file

    return upload_file(
        path,
        connection_type=CONNECTION_TYPE,
        **options,
    )


def _capture_metadata() -> dict[str, object]:
    return {
        "cameraModel": None,
        "bayerPattern": None,
        "colorFormat": None,
        "exposureSeconds": None,
        "gain": None,
        "temperatureCelsius": None,
        "binning": None,
        "capturedAt": None,
        "captureSoftware": "Siril",
    }


def _sirilpy() -> Any:
    try:
        import sirilpy
    except ImportError as error:
        raise RuntimeError(
            "This integration must be launched by Siril with sirilpy available."
        ) from error
    return sirilpy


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
    image_path = _require_finished_file(str(path), "The Siril image is not saved.")
    options = {
        key: value
        for key, value in {
            "source_key": source_key or _source_key(image_path),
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
        return client.upload_file(image_path, source_type=CONNECTION_TYPE, **options)

    from astronomy_cloud import upload_file

    return upload_file(
        image_path,
        connection_type=CONNECTION_TYPE,
        source_type=CONNECTION_TYPE,
        **options,
    )


def _parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="Install the Siril scripts or upload a saved Siril file."
    )
    parser.add_argument("path", nargs="?")
    parser.add_argument(
        "--install-scripts",
        metavar="DIRECTORY",
        help="Install both Astronomy Cloud commands in a configured Siril scripts directory.",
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
        if args.install_scripts:
            if args.path is not None:
                raise RuntimeError(
                    "A file cannot be uploaded while installing Siril scripts."
                )
            install_scripts(args.install_scripts)
            print("Astronomy Cloud was installed in the Siril scripts directory.")
            return 0
        if args.path is None:
            raise RuntimeError("Provide a saved Siril file or --install-scripts.")
        send_to_astronomy_cloud(
            args.path,
            target_name=args.target_name,
            project_kind=args.project_kind,
            observed_at=args.observed_at,
            frame_type=args.frame_type,
            project_id=args.project_id,
            session_id=args.session_id,
        )
        print("The saved Siril file was sent to Astronomy Cloud.")
        return 0
    except (FileNotFoundError, RuntimeError):
        print("Astronomy Cloud could not access the saved Siril file.", file=sys.stderr)
        return 2
    except Exception:
        print("The Astronomy Cloud upload failed.", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
