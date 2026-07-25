from __future__ import annotations

import argparse
import hashlib
import os
import subprocess
import sys
import tempfile
from importlib import resources
from pathlib import Path
from typing import Mapping, Protocol


SOURCE_TYPE = CONNECTION_TYPE = "DS9_PLUGIN"
_ANALYSIS_RESOURCE = ("assets", "ds9", "astronomy-cloud.ds9")


class UploadClient(Protocol):
    def upload_file(self, path: str | os.PathLike[str], **kwargs: object) -> object: ...


class Ds9IntegrationError(RuntimeError):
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
        return client.upload_file(path, source_type=CONNECTION_TYPE, **options)

    from astronomy_cloud import upload_file

    return upload_file(
        path,
        connection_type=CONNECTION_TYPE,
        source_type=CONNECTION_TYPE,
        **options,
    )


def _source_key(path: Path) -> str:
    identity = os.path.normcase(os.path.abspath(os.fspath(path)))
    digest = hashlib.sha256(os.fsencode(identity)).hexdigest()
    return f"ds9:{digest}"


def current_file(access_point: str = "ds9", *, timeout: float = 10) -> Path:
    try:
        response = subprocess.run(
            ["xpaget", access_point, "file"],
            check=True,
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
            text=True,
            timeout=timeout,
        )
    except FileNotFoundError as exc:
        raise Ds9IntegrationError("The XPA client command is not installed.") from exc
    except subprocess.TimeoutExpired as exc:
        raise Ds9IntegrationError("DS9 did not answer the XPA request.") from exc
    except subprocess.CalledProcessError as exc:
        raise Ds9IntegrationError("DS9 rejected the XPA request.") from exc

    value = response.stdout.strip()
    if not value or "\n" in value or "\x00" in value:
        raise Ds9IntegrationError("The active DS9 frame is not backed by a local file.")

    candidate = value
    while candidate:
        path = Path(candidate).expanduser()
        try:
            resolved = path.resolve(strict=True)
        except OSError:
            resolved = None
        if resolved is not None and resolved.is_file():
            return resolved

        if candidate.endswith("]") and "[" in candidate:
            candidate = candidate[: candidate.rfind("[")]
            continue
        break

    raise Ds9IntegrationError(
        "The active DS9 frame is not backed by an accessible local file."
    )


def install_analysis_menu(destination: str | os.PathLike[str] | None = None) -> None:
    target = (
        Path(destination).expanduser()
        if destination is not None
        else Path.home() / "bin" / "astronomy-cloud.ds9"
    )
    target.parent.mkdir(mode=0o700, parents=True, exist_ok=True)

    menu = _analysis_resource().read_bytes()
    temporary_name: str | None = None
    try:
        with tempfile.NamedTemporaryFile(
            dir=target.parent, prefix=".astronomy-cloud-", delete=False
        ) as temporary:
            temporary.write(menu)
            temporary.flush()
            os.fsync(temporary.fileno())
            temporary_name = temporary.name
        os.chmod(temporary_name, 0o644)
        os.replace(temporary_name, target)
        temporary_name = None
    finally:
        if temporary_name is not None:
            try:
                os.unlink(temporary_name)
            except FileNotFoundError:
                pass


def load_analysis_menu(access_point: str = "ds9", *, timeout: float = 10) -> None:
    resource = _analysis_resource()
    try:
        with resources.as_file(resource) as menu_path:
            subprocess.run(
                ["xpaset", "-p", access_point, "analysis", "load", str(menu_path)],
                check=True,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                timeout=timeout,
            )
    except FileNotFoundError as exc:
        raise Ds9IntegrationError("The XPA client command is not installed.") from exc
    except subprocess.TimeoutExpired as exc:
        raise Ds9IntegrationError("DS9 did not answer the XPA request.") from exc
    except subprocess.CalledProcessError as exc:
        raise Ds9IntegrationError("DS9 rejected the analysis-menu request.") from exc


def _analysis_resource() -> resources.abc.Traversable:
    resource = resources.files("astronomy_cloud")
    for segment in _ANALYSIS_RESOURCE:
        resource = resource.joinpath(segment)
    return resource


def _parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="Send the active SAOImage DS9 file to Astronomy Cloud."
    )
    parser.add_argument("path", nargs="?", help=argparse.SUPPRESS)
    parser.add_argument(
        "--xpa", default="ds9", help="DS9 XPA access-point name (default: ds9)."
    )
    parser.add_argument(
        "--install-menu",
        action="store_true",
        help="Install the Astronomy Cloud analysis menu for future DS9 sessions.",
    )
    parser.add_argument(
        "--load-menu",
        action="store_true",
        help="Load the Astronomy Cloud analysis menu into the running DS9 session.",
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
        if args.install_menu or args.load_menu:
            if args.path is not None:
                raise Ds9IntegrationError(
                    "A file cannot be sent while installing the DS9 menu."
                )
            if args.install_menu:
                install_analysis_menu()
            if args.load_menu:
                load_analysis_menu(args.xpa)
            print("Astronomy Cloud is available from the DS9 Analysis menu.")
            return 0

        path = (
            Path(args.path).expanduser().resolve(strict=True)
            if args.path is not None
            else current_file(args.xpa)
        )
        if not path.is_file():
            raise Ds9IntegrationError(
                "The selected DS9 frame is not backed by a local file."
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
        print("The active DS9 file was sent to Astronomy Cloud.")
        return 0
    except (Ds9IntegrationError, FileNotFoundError):
        print("Astronomy Cloud could not access the active DS9 file.", file=sys.stderr)
        return 2
    except Exception:
        print("The Astronomy Cloud upload failed.", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
