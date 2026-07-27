from __future__ import annotations

import argparse
import json
import logging
import os
import sys
import webbrowser
from collections.abc import Mapping, Sequence
from dataclasses import asdict
from typing import cast

from ._version import __version__
from .client import AstronomyCloudClient, DEFAULT_BASE_URL
from .errors import AstronomyCloudError, TransferQueuedError
from .models import (
    ConnectionType,
    FrameType,
    JsonValue,
    ProjectKind,
)


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="astronomy-cloud",
        description="Upload completed astronomy files to Astronomy Cloud.",
    )
    parser.add_argument(
        "--base-url",
        default=os.environ.get("ASTRONOMY_CLOUD_URL", DEFAULT_BASE_URL),
    )
    parser.add_argument(
        "--connection-type",
        choices=[item.value for item in ConnectionType],
        default=os.environ.get("ASTRONOMY_CLOUD_CONNECTION_TYPE"),
    )
    parser.add_argument(
        "--credential-key",
        default=os.environ.get("ASTRONOMY_CLOUD_CREDENTIAL_KEY", "default"),
    )
    parser.add_argument(
        "--device-name",
        default=os.environ.get("ASTRONOMY_CLOUD_DEVICE_NAME"),
    )
    parser.add_argument(
        "--state-db",
        default=os.environ.get("ASTRONOMY_CLOUD_STATE_PATH"),
    )
    parser.add_argument("--timeout", type=float, default=120)
    parser.add_argument("--upload-timeout", type=float, default=900)
    parser.add_argument("--max-attempts", type=int, default=5)
    parser.add_argument(
        "--bandwidth-limit",
        type=int,
        default=0,
        metavar="BYTES_PER_SECOND",
    )
    parser.add_argument("--verbose", action="store_true")
    parser.add_argument("--version", action="version", version=__version__)
    commands = parser.add_subparsers(dest="command", required=True)

    login = commands.add_parser("login", help="Pair this connector in a browser.")
    login.add_argument("--no-browser", action="store_true")

    commands.add_parser("logout", help="Remove local connector credentials.")

    projects = commands.add_parser("projects", help="List available Cloud projects.")
    projects.add_argument("--json", action="store_true")

    capabilities = commands.add_parser(
        "capabilities",
        help="Show server-advertised upload capabilities.",
    )
    capabilities.add_argument("--json", action="store_true")
    capabilities.add_argument("--anonymous", action="store_true")

    heartbeat = commands.add_parser("heartbeat", help="Send a connector heartbeat.")
    heartbeat.add_argument("--state", type=_json_mapping)

    upload = commands.add_parser("upload", help="Upload one completed file.")
    upload.add_argument("path")
    upload.add_argument(
        "--source-type",
        choices=[item.value for item in ConnectionType],
    )
    upload.add_argument("--source-key")
    upload.add_argument("--relative-path")
    upload.add_argument("--name")
    upload.add_argument("--media-type")
    upload.add_argument("--target-name")
    upload.add_argument(
        "--project-kind",
        choices=[item.value for item in ProjectKind],
    )
    upload.add_argument("--observed-at")
    upload.add_argument(
        "--frame-type",
        choices=[item.value for item in FrameType],
    )
    upload.add_argument("--capture-metadata", type=_json_mapping)
    upload.add_argument("--sidecar-metadata", type=_json_mapping)
    upload.add_argument("--project-id")
    upload.add_argument("--session-id")
    upload.add_argument("--ingestion-batch-id")
    upload.add_argument("--ingestion-stream-key")
    upload.add_argument("--json", action="store_true")

    resume = commands.add_parser(
        "resume",
        help="Resume durable transfers whose retry time has arrived.",
    )
    resume.add_argument("--include-failed", action="store_true")
    resume.add_argument("--limit", type=_positive_integer)
    resume.add_argument("--json", action="store_true")

    status = commands.add_parser("status", help="Show durable transfer counts.")
    status.add_argument("--json", action="store_true")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    parser = build_parser()
    arguments = parser.parse_args(argv)
    logging.basicConfig(
        level=logging.INFO if arguments.verbose else logging.WARNING,
        format="%(levelname)s %(message)s",
    )
    source_type = getattr(arguments, "source_type", None)
    connection_type = (
        arguments.connection_type or source_type or ConnectionType.PYTHON_PACKAGE.value
    )
    try:
        with AstronomyCloudClient(
            arguments.base_url,
            device_name=arguments.device_name,
            connection_type=connection_type,
            credential_key=arguments.credential_key,
            state_path=arguments.state_db,
            timeout=arguments.timeout,
            upload_timeout=arguments.upload_timeout,
            max_attempts=arguments.max_attempts,
            bandwidth_limit_bps=arguments.bandwidth_limit,
        ) as client:
            return _run(arguments, client)
    except TransferQueuedError as error:
        print(
            json.dumps(
                {
                    "state": "RETRY",
                    "transferId": error.transfer_id,
                    "code": error.code,
                    "nextAttemptAt": error.retry_at,
                },
                separators=(",", ":"),
            ),
        )
        return 75
    except OSError:
        print(
            "A local or network I/O error prevented the Astronomy Cloud operation.",
            file=sys.stderr,
        )
        return 1
    except (AstronomyCloudError, ValueError) as error:
        print(str(error), file=sys.stderr)
        return 1


def _run(arguments: argparse.Namespace, client: AstronomyCloudClient) -> int:
    if arguments.command == "login":
        authorization = client.begin_device_authorization()
        verification_url = (
            authorization.verification_uri_complete or authorization.verification_uri
        )
        print(f"Open: {verification_url}")
        print(f"Code: {authorization.user_code}")
        if not arguments.no_browser:
            webbrowser.open(verification_url)
        client.complete_device_authorization(authorization)
        print("Astronomy Cloud connector paired.")
        return 0
    if arguments.command == "logout":
        client.disconnect()
        print("Local connector credentials removed.")
        return 0
    if arguments.command == "projects":
        projects = client.list_projects()
        if arguments.json:
            _print_json([asdict(project) for project in projects])
        else:
            for project in projects:
                role = f" [{project.system_role}]" if project.system_role else ""
                print(f"{project.id}\t{project.name}\t{project.kind}{role}")
        return 0
    if arguments.command == "capabilities":
        capabilities = client.get_capabilities(
            authenticated=False if arguments.anonymous else None,
            refresh=True,
        )
        value = {
            "supportedExtensions": sorted(capabilities.supported_extensions),
            "maximumFileBytes": capabilities.maximum_file_bytes,
            "directPartBytes": capabilities.direct_part_bytes,
            "maximumParts": capabilities.maximum_parts,
            "connectorImportsConfigured": capabilities.connector_imports_configured,
        }
        _print_json(value)
        return 0
    if arguments.command == "heartbeat":
        client.heartbeat(arguments.state)
        print("Heartbeat accepted.")
        return 0
    if arguments.command == "upload":
        result = client.upload_file(
            arguments.path,
            source_type=arguments.source_type,
            source_key=arguments.source_key,
            relative_path=arguments.relative_path,
            name=arguments.name,
            media_type=arguments.media_type,
            target_name=arguments.target_name,
            project_kind=arguments.project_kind,
            observed_at=arguments.observed_at,
            frame_type=arguments.frame_type,
            capture_metadata=arguments.capture_metadata,
            sidecar_metadata=arguments.sidecar_metadata,
            project_id=arguments.project_id,
            session_id=arguments.session_id,
            ingestion_batch_id=arguments.ingestion_batch_id,
            ingestion_stream_key=arguments.ingestion_stream_key,
        )
        value = _upload_result(result)
        if arguments.json:
            _print_json(value)
        else:
            print(
                f"Uploaded asset {result.asset_id}"
                f"{' (already imported)' if result.deduplicated else ''}.",
            )
        return 0
    if arguments.command == "resume":
        results = client.resume_pending(
            include_failed=arguments.include_failed,
            limit=arguments.limit,
        )
        values = [_upload_result(result) for result in results]
        if arguments.json:
            _print_json(values)
        else:
            print(f"Completed {len(results)} transfer(s).")
        return 0
    if arguments.command == "status":
        status = client.transfer_status()
        value = asdict(status)
        if arguments.json:
            _print_json(value)
        else:
            print(
                " ".join(f"{key}={item}" for key, item in value.items()),
            )
        return 0
    raise ValueError("Unknown command.")


def _upload_result(result: object) -> dict[str, object]:
    raw = asdict(result)
    state = raw.get("state")
    if isinstance(state, str):
        pass
    elif hasattr(state, "value"):
        raw["state"] = state.value
    return cast(dict[str, object], raw)


def _json_mapping(value: str) -> Mapping[str, JsonValue]:
    try:
        parsed = json.loads(value)
    except json.JSONDecodeError as error:
        raise argparse.ArgumentTypeError("Expected a valid JSON object.") from error
    if not isinstance(parsed, dict):
        raise argparse.ArgumentTypeError("Expected a JSON object.")
    return cast(Mapping[str, JsonValue], parsed)


def _positive_integer(value: str) -> int:
    parsed = int(value)
    if parsed < 1:
        raise argparse.ArgumentTypeError("Expected a positive integer.")
    return parsed


def _print_json(value: object) -> None:
    print(
        json.dumps(
            value,
            ensure_ascii=False,
            separators=(",", ":"),
            default=lambda item: item.value if hasattr(item, "value") else str(item),
        ),
    )
