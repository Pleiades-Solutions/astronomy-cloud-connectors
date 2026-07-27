from __future__ import annotations

import hashlib
import json
import logging
import os
import platform
import threading
import time
import uuid
from collections.abc import Callable, Mapping
from dataclasses import replace
from datetime import datetime, timedelta, timezone
from pathlib import Path
from urllib.parse import urlparse

import requests
from filelock import FileLock
from platformdirs import user_state_path

from ._version import __version__
from .credentials import CredentialStore, KeyringCredentialStore
from .errors import (
    ApiError,
    AuthenticationRequiredError,
    SourceChangedError,
    TransferQueuedError,
    UnsupportedFileError,
)
from .http import HttpTransport
from .models import (
    Capabilities,
    ConnectionType,
    Credentials,
    DeviceAuthorization,
    FrameType,
    ImportDestination,
    ImportPreparation,
    ImportSource,
    JsonValue,
    MultipartState,
    PreparedUpload,
    ProjectKind,
    ProjectSummary,
    TransferState,
    TransferStatus,
    UploadResult,
    connection_type_value,
    enum_value,
    parse_datetime,
)
from .retry import exponential_backoff, with_jitter
from .transfers import (
    SqliteTransferStore,
    TransferRecord,
    UploadCandidate,
    checksum_sha256,
    default_source_key,
)
from .uploader import DirectMultipartUploader


DEFAULT_BASE_URL = "https://cloud.astronomy.store"
_API_PREFIX = "/api/cloud"
_REFRESH_WINDOW = timedelta(minutes=5)


class AstronomyCloudClient:
    def __init__(
        self,
        base_url: str = DEFAULT_BASE_URL,
        *,
        device_name: str | None = None,
        connection_type: ConnectionType | str = ConnectionType.PYTHON_PACKAGE,
        credential_key: str = "default",
        state_path: str | os.PathLike[str] | None = None,
        timeout: float = 120,
        upload_timeout: float = 900,
        max_attempts: int = 5,
        bandwidth_limit_bps: int = 0,
        credential_store: CredentialStore | None = None,
        session: requests.Session | None = None,
        logger: logging.Logger | None = None,
    ) -> None:
        self.base_url = _normalize_base_url(base_url)
        self.connection_type = connection_type_value(connection_type)
        self.device_name = (
            device_name.strip()
            if device_name and device_name.strip()
            else f"{platform.node() or 'Python'} Python"
        )
        if len(self.device_name) > 128:
            self.device_name = self.device_name[:128]
        self.credential_key = credential_key
        self._credential_identity = (
            f"{self.base_url}\n{self.connection_type}\n{credential_key}"
        )
        self._credential_store = credential_store or KeyringCredentialStore()
        self._credentials: Credentials | None = None
        self._credentials_loaded = False
        self._credential_lock = threading.RLock()
        uses_default_state_path = state_path is None
        state_file = (
            Path(state_path).expanduser()
            if not uses_default_state_path
            else user_state_path(
                "astronomy-cloud",
                "Pleiades Solutions",
                ensure_exists=False,
            )
            / "transfers.sqlite3"
        )
        state_file.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
        if uses_default_state_path and os.name != "nt":
            state_file.parent.chmod(0o700)
        self._store = SqliteTransferStore(state_file)
        lock_digest = hashlib.sha256(
            self._credential_identity.encode("utf-8"),
        ).hexdigest()
        self._refresh_lock = FileLock(
            str(state_file.parent / f".credentials-{lock_digest}.lock"),
            timeout=30,
        )
        self._transport = HttpTransport(
            user_agent=f"AstronomyCloudPython/{__version__}",
            timeout=max(1.0, timeout),
            upload_timeout=max(1.0, upload_timeout),
            maximum_attempts=max(1, max_attempts),
            session=session,
        )
        self._uploader = DirectMultipartUploader(
            self,
            bandwidth_limit_bps=max(0, bandwidth_limit_bps),
        )
        self._logger = logger or logging.getLogger("astronomy_cloud")
        self._capabilities_cache: tuple[float, Capabilities] | None = None
        self._closed = False

    def __enter__(self) -> "AstronomyCloudClient":
        return self

    def __exit__(self, *_args: object) -> None:
        self.close()

    def close(self) -> None:
        if self._closed:
            return
        self._closed = True
        self._transport.close()

    def create_spool_path(self, *, suffix: str = "") -> Path:
        safe_suffix = (
            suffix if suffix.startswith(".") else f".{suffix}" if suffix else ""
        )
        if "/" in safe_suffix or "\\" in safe_suffix or len(safe_suffix) > 32:
            raise ValueError("The spool suffix is invalid.")
        spool = self._store.database_path.parent / "spool"
        spool.mkdir(mode=0o700, parents=True, exist_ok=True)
        if os.name != "nt":
            spool.chmod(0o700)
        return spool / f"{uuid.uuid4().hex}{safe_suffix}"

    def begin_device_authorization(self) -> DeviceAuthorization:
        value = self._request_json(
            "POST",
            "/connections/device-authorizations",
            body={
                "connectionType": self.connection_type,
                "name": self.device_name,
                "platform": platform.platform()[:64] or None,
                "clientVersion": __version__,
            },
            authenticated=False,
        )
        authorization = value.get(
            "deviceAuthorization", value.get("authorization", value)
        )
        if not isinstance(authorization, Mapping):
            raise ValueError("The device authorization response is invalid.")
        return DeviceAuthorization.from_json(authorization)

    def poll_device_authorization(
        self,
        authorization: DeviceAuthorization,
    ) -> Credentials:
        if authorization.expires_at <= datetime.now(timezone.utc):
            raise ApiError(
                400,
                "DEVICE_CODE_EXPIRED",
                "The device authorization has expired.",
            )
        value = self._token_request(
            {
                "grantType": "urn:ietf:params:oauth:grant-type:device_code",
                "deviceCode": authorization.device_code,
            },
        )
        credentials = Credentials.from_token_json(value)
        self._save_credentials(credentials)
        return credentials

    def complete_device_authorization(
        self,
        authorization: DeviceAuthorization,
        *,
        poll_callback: Callable[[], None] | None = None,
    ) -> Credentials:
        interval = max(1.0, float(authorization.interval_seconds))
        while datetime.now(timezone.utc) < authorization.expires_at:
            try:
                return self.poll_device_authorization(authorization)
            except ApiError as error:
                code = (error.code or "").upper()
                if code not in {"AUTHORIZATION_PENDING", "SLOW_DOWN"}:
                    raise
                if code == "SLOW_DOWN":
                    interval += 5.0
                if poll_callback is not None:
                    poll_callback()
                time.sleep(error.retry_after or interval)
        raise ApiError(
            400,
            "DEVICE_CODE_EXPIRED",
            "The device authorization has expired.",
        )

    def has_credentials(self) -> bool:
        with self._credential_lock:
            self._load_credentials()
            return self._credentials is not None

    def disconnect(self) -> None:
        with self._credential_lock:
            self._credentials = None
            self._credentials_loaded = True
            self._credential_store.delete(self._credential_identity)

    def list_projects(self) -> list[ProjectSummary]:
        value = self._request_json("GET", "/projects", authenticated=True)
        projects = value.get("projects")
        if not isinstance(projects, list):
            raise ValueError("Astronomy Cloud returned an invalid project list.")
        return [
            ProjectSummary.from_json(item)
            for item in projects
            if isinstance(item, Mapping)
        ]

    def get_capabilities(
        self,
        *,
        authenticated: bool | None = None,
        refresh: bool = False,
    ) -> Capabilities:
        if not refresh and self._capabilities_cache is not None:
            cached_at, capabilities = self._capabilities_cache
            if time.monotonic() - cached_at < 300:
                return capabilities
        if authenticated is None:
            authenticated = self.has_credentials()
        value = self._request_json(
            "GET",
            "/capabilities",
            authenticated=authenticated,
        )
        root = value.get("capabilities", value)
        if not isinstance(root, Mapping):
            raise ValueError("Astronomy Cloud returned invalid capabilities.")
        upload = root.get("upload", root.get("imports", root))
        if not isinstance(upload, Mapping):
            raise ValueError("Astronomy Cloud returned invalid upload capabilities.")
        raw_extensions = (
            upload.get("supportedExtensions")
            or upload.get("supportedUploadExtensions")
            or upload.get("extensions")
        )
        if not isinstance(raw_extensions, list):
            raise ValueError("Astronomy Cloud did not return supported upload formats.")
        extensions = frozenset(
            item.lower().lstrip(".")
            for item in raw_extensions
            if isinstance(item, str) and item.strip(".")
        )
        if not extensions:
            raise ValueError("Astronomy Cloud did not return supported upload formats.")
        capabilities = Capabilities(
            supported_extensions=extensions,
            maximum_file_bytes=_optional_integer(
                upload.get("maximumFileBytes")
                or upload.get("maxFileBytes")
                or upload.get("maximumUploadBytes"),
            ),
            direct_part_bytes=_optional_integer(upload.get("directPartBytes")),
            maximum_parts=_optional_integer(upload.get("maximumParts")),
            connector_imports_configured=bool(
                root.get("connectorImportsConfigured", False),
            ),
        )
        self._capabilities_cache = (time.monotonic(), capabilities)
        return capabilities

    def heartbeat(self, state: Mapping[str, JsonValue] | None = None) -> None:
        self._request_json(
            "POST",
            "/connections/heartbeat",
            body={
                "clientVersion": __version__,
                "state": dict(state) if state is not None else None,
            },
            authenticated=True,
        )

    def create_ingestion_batch(
        self,
        idempotency_key: str | None = None,
    ) -> str:
        value = self._request_json(
            "POST",
            "/ingestion-batches",
            body={"idempotencyKey": idempotency_key or str(uuid.uuid4())},
            authenticated=True,
        )
        batch = value.get("batch")
        if not isinstance(batch, Mapping):
            raise ValueError("Astronomy Cloud returned an invalid ingestion batch.")
        batch_id = batch.get("id")
        if not isinstance(batch_id, str) or not batch_id:
            raise ValueError("Astronomy Cloud returned an invalid ingestion batch.")
        return batch_id

    def close_ingestion_batch(self, batch_id: str) -> None:
        self._request_json(
            "POST",
            f"/ingestion-batches/{batch_id}/close",
            body={"reason": "CLIENT"},
            authenticated=True,
        )

    def prepare_import(
        self,
        source: ImportSource,
        destination: ImportDestination | None = None,
        *,
        ingestion_batch_id: str | None = None,
        ingestion_stream_key: str | None = None,
    ) -> ImportPreparation:
        if source.type != self.connection_type:
            raise ValueError(
                "The import source type must match the paired connector type.",
            )
        value = self._request_json(
            "POST",
            "/imports/prepare",
            body={
                "source": source.to_json(),
                "destination": destination.to_json() if destination else None,
                **(
                    {
                        "ingestion": selection,
                    }
                    if (
                        selection := _ingestion_selection(
                            ingestion_batch_id,
                            ingestion_stream_key,
                        )
                    )
                    else {}
                ),
            },
            authenticated=True,
        )
        preparation = value.get("preparation")
        if not isinstance(preparation, Mapping):
            raise ValueError("Astronomy Cloud returned an invalid import preparation.")
        return ImportPreparation.from_json(preparation)

    def get_multipart_state(self, upload: PreparedUpload) -> MultipartState:
        value = self._upload_json(
            "GET",
            f"{upload.tus_url.rstrip('/')}/multipart",
            upload,
        )
        state = value.get("state")
        if not isinstance(state, Mapping):
            raise ValueError("Astronomy Cloud returned an invalid multipart state.")
        return MultipartState.from_json(state)

    def create_multipart_part_url(
        self,
        upload: PreparedUpload,
        part_number: int,
        byte_size: int,
    ) -> str:
        value = self._upload_json(
            "POST",
            f"{upload.tus_url.rstrip('/')}/multipart/parts/{part_number}",
            upload,
            {"byteSize": byte_size},
        )
        url = value.get("url")
        if not isinstance(url, str) or urlparse(url).scheme not in {"http", "https"}:
            raise ValueError("Astronomy Cloud returned an invalid signed upload URL.")
        return url

    def complete_multipart(self, upload: PreparedUpload) -> None:
        self._upload_json(
            "POST",
            f"{upload.tus_url.rstrip('/')}/multipart/complete",
            upload,
        )

    def finalize_upload(
        self,
        upload: PreparedUpload,
        checksum: str,
    ) -> tuple[str, str | None]:
        value = self._upload_json(
            "POST",
            f"{upload.tus_url.rstrip('/')}/finalize",
            upload,
            {"checksumSha256": checksum},
        )
        asset_id = value.get("assetId")
        inspection_job_id = value.get("inspectionJobId")
        if not isinstance(asset_id, str) or not asset_id:
            raise ValueError("Astronomy Cloud returned an invalid finalization.")
        return (
            asset_id,
            inspection_job_id
            if isinstance(inspection_job_id, str) and inspection_job_id
            else None,
        )

    def put_presigned_part(
        self,
        url: str,
        byte_size: int,
        data_factory: Callable[[], object],
    ) -> None:
        self._transport.upload(
            url,
            byte_size=byte_size,
            data_factory=data_factory,
        )

    def upload_file(
        self,
        path: str | os.PathLike[str],
        *,
        source_type: ConnectionType | str | None = None,
        source_key: str | None = None,
        relative_path: str | os.PathLike[str] | None = None,
        name: str | None = None,
        media_type: str | None = None,
        target_name: str | None = None,
        project_kind: ProjectKind | str | None = None,
        observed_at: datetime | str | None = None,
        frame_type: FrameType | str | None = None,
        capture_metadata: Mapping[str, JsonValue] | None = None,
        sidecar_metadata: Mapping[str, JsonValue] | None = None,
        project_id: str | None = None,
        session_id: str | None = None,
        ingestion_batch_id: str | None = None,
        ingestion_stream_key: str | None = None,
        progress: Callable[[int, int], None] | None = None,
        _delete_source_on_completion: bool = False,
    ) -> UploadResult:
        _ingestion_selection(ingestion_batch_id, ingestion_stream_key)
        resolved_source_type = connection_type_value(
            source_type or self.connection_type,
        )
        if resolved_source_type != self.connection_type:
            raise ValueError(
                "The upload source type must match the paired connector type.",
            )
        source_path = Path(path).expanduser()
        resolved_path = source_path.resolve(strict=True)
        destination = (
            ImportDestination(project_id=project_id, session_id=session_id)
            if project_id or session_id
            else None
        )
        candidate = UploadCandidate.from_file(
            source_path,
            source_key=source_key
            or default_source_key(resolved_path, resolved_source_type),
            source_type=resolved_source_type,
            relative_path=relative_path,
            name=name,
            media_type=media_type,
            target_name=target_name,
            project_kind=_validated_enum(project_kind, ProjectKind),
            observed_at=parse_datetime(observed_at),
            frame_type=_validated_enum(frame_type, FrameType),
            capture_metadata=capture_metadata,
            sidecar_metadata=sidecar_metadata,
            destination=destination,
            delete_source_on_completion=_delete_source_on_completion,
        )
        self._validate_candidate(candidate)
        transfer = self._store.enqueue(candidate)
        if transfer.state == TransferState.COMPLETED:
            return self._completed_result(transfer)
        if transfer.state in {TransferState.FAILED, TransferState.SUPERSEDED}:
            transfer = self._store.save(
                replace(
                    transfer,
                    state=TransferState.PENDING,
                    attempts=0,
                    next_attempt_at=None,
                    error_code=None,
                    upload=None,
                ),
            )
        return self._run_transfer(
            transfer,
            progress=progress,
            ingestion_batch_id=ingestion_batch_id,
            ingestion_stream_key=ingestion_stream_key,
        )

    def resume_pending(
        self,
        *,
        include_failed: bool = False,
        limit: int | None = None,
        progress: Callable[[int, int], None] | None = None,
    ) -> list[UploadResult]:
        results: list[UploadResult] = []
        due = self._store.due(
            include_failed=include_failed,
            source_type=self.connection_type,
        )
        for record in due[:limit] if limit is not None else due:
            if record.state == TransferState.FAILED:
                record = self._store.save(
                    replace(
                        record,
                        state=TransferState.PENDING,
                        attempts=0,
                        next_attempt_at=None,
                        error_code=None,
                    ),
                )
            try:
                results.append(self._run_transfer(record, progress=progress))
            except TransferQueuedError:
                continue
        return results

    def transfer_status(self) -> TransferStatus:
        return self._store.status(source_type=self.connection_type)

    def _run_transfer(
        self,
        transfer: TransferRecord,
        *,
        progress: Callable[[int, int], None] | None,
        ingestion_batch_id: str | None = None,
        ingestion_stream_key: str | None = None,
    ) -> UploadResult:
        path = Path(transfer.candidate.file_path)
        try:
            snapshot = transfer.candidate.snapshot()
            transfer.candidate.assert_matches(snapshot)
            transfer = self._store.save(
                replace(
                    transfer,
                    state=TransferState.HASHING,
                    next_attempt_at=None,
                    error_code=None,
                ),
            )
            checksum = checksum_sha256(path, snapshot)
            transfer = self._store.save(
                replace(
                    transfer,
                    state=TransferState.PREPARING,
                    checksum_sha256=checksum,
                ),
            )
            automatic_batch_id = (
                self.create_ingestion_batch()
                if ingestion_batch_id is None and ingestion_stream_key is None
                else None
            )
            selected_batch_id = ingestion_batch_id or automatic_batch_id
            try:
                preparation = self.prepare_import(
                    transfer.candidate.to_source(checksum),
                    transfer.candidate.destination,
                    ingestion_batch_id=selected_batch_id,
                    ingestion_stream_key=ingestion_stream_key,
                )
            finally:
                if automatic_batch_id is not None:
                    self.close_ingestion_batch(automatic_batch_id)
            resolved_destination = preparation.destination
            if preparation.asset_id is not None and preparation.upload is None:
                transfer = self._store.save(
                    replace(
                        transfer,
                        state=TransferState.COMPLETED,
                        asset_id=preparation.asset_id,
                        deduplicated=preparation.deduplicated,
                        destination=resolved_destination,
                        upload=None,
                    ),
                )
                self._logger.info(
                    "transfer.completed asset_id=%s bytes=%d deduplicated=%s",
                    transfer.asset_id,
                    transfer.candidate.byte_size,
                    transfer.deduplicated,
                )
                return self._completed_result(transfer)
            upload = preparation.upload
            if upload is None:
                raise ApiError(
                    409,
                    "IMPORT_UPLOAD_NOT_READY",
                    "Astronomy Cloud did not return an upload for this import.",
                )
            if upload.expected_bytes != snapshot.byte_size:
                raise ValueError(
                    "The prepared upload length differs from the source file.",
                )
            transfer = self._store.save(
                replace(
                    transfer,
                    state=TransferState.UPLOADING,
                    upload=upload,
                    asset_id=upload.asset_id,
                    deduplicated=preparation.deduplicated,
                    destination=resolved_destination,
                ),
            )
            self._uploader.upload(
                path,
                upload,
                snapshot,
                progress=progress,
            )
            snapshot.assert_unchanged(path)
            transfer = self._store.save(
                replace(transfer, state=TransferState.FINALIZING),
            )
            asset_id, inspection_job_id = self.finalize_upload(upload, checksum)
            transfer = self._store.save(
                replace(
                    transfer,
                    state=TransferState.COMPLETED,
                    asset_id=asset_id,
                    inspection_job_id=inspection_job_id,
                    upload=None,
                    error_code=None,
                    next_attempt_at=None,
                ),
            )
            self._logger.info(
                "transfer.completed asset_id=%s bytes=%d deduplicated=%s",
                asset_id,
                transfer.candidate.byte_size,
                transfer.deduplicated,
            )
            return self._completed_result(transfer)
        except SourceChangedError:
            self._store.save(
                replace(
                    transfer,
                    state=TransferState.SUPERSEDED,
                    upload=None,
                    error_code="SOURCE_CHANGED",
                    next_attempt_at=None,
                ),
            )
            self._logger.warning("transfer.superseded code=SOURCE_CHANGED")
            raise
        except Exception as error:
            if self._is_transient(error):
                attempts = transfer.attempts + 1
                retry_delay = (
                    error.retry_after
                    if isinstance(error, ApiError) and error.retry_after is not None
                    else with_jitter(exponential_backoff(attempts))
                )
                retry_at = datetime.now(timezone.utc) + timedelta(seconds=retry_delay)
                code = _safe_error_code(error)
                saved = self._store.save(
                    replace(
                        transfer,
                        state=TransferState.RETRY,
                        attempts=attempts,
                        next_attempt_at=retry_at,
                        error_code=code,
                    ),
                )
                self._logger.warning(
                    "transfer.retry code=%s attempt=%d",
                    code,
                    attempts,
                )
                raise TransferQueuedError(
                    saved.id,
                    code,
                    retry_at.isoformat(),
                ) from error
            code = _safe_error_code(error)
            self._store.save(
                replace(
                    transfer,
                    state=TransferState.FAILED,
                    upload=None,
                    error_code=code,
                    next_attempt_at=None,
                ),
            )
            self._logger.error("transfer.failed code=%s", code)
            raise

    def _validate_candidate(self, candidate: UploadCandidate) -> None:
        capabilities = self.get_capabilities(authenticated=True)
        if not capabilities.connector_imports_configured:
            raise ApiError(
                403,
                "CONNECTOR_IMPORTS_DISABLED",
                "Connector imports are not enabled for this Astronomy Cloud account.",
            )
        extension = Path(candidate.name).suffix.lower().lstrip(".")
        if extension not in capabilities.supported_extensions:
            raise UnsupportedFileError(
                "This file format is not accepted by Astronomy Cloud.",
            )
        if (
            capabilities.maximum_file_bytes is not None
            and candidate.byte_size > capabilities.maximum_file_bytes
        ):
            raise UnsupportedFileError(
                "This file exceeds the maximum upload size.",
            )

    def _request_json(
        self,
        method: str,
        route: str,
        *,
        body: Mapping[str, object] | None = None,
        authenticated: bool,
    ) -> dict[str, object]:
        for authorization_attempt in range(2):
            headers: dict[str, str] = {}
            if authenticated:
                headers["Authorization"] = (
                    f"Bearer {self._access_token(force_refresh=authorization_attempt > 0)}"
                )
            try:
                return self._transport.request_json(
                    method,
                    self._resolve_url(route),
                    body=body,
                    headers=headers,
                )
            except ApiError as error:
                if (
                    authenticated
                    and error.status_code == 401
                    and authorization_attempt == 0
                ):
                    continue
                raise
        raise AuthenticationRequiredError(
            "Connector authentication could not be refreshed.",
        )

    def _upload_json(
        self,
        method: str,
        route: str,
        upload: PreparedUpload,
        body: Mapping[str, object] | None = None,
    ) -> dict[str, object]:
        headers = dict(upload.headers)
        if not any(key.lower() == "authorization" for key in headers):
            headers["Authorization"] = f"CloudUpload {upload.upload_token}"
        return self._transport.request_json(
            method,
            self._resolve_url(route),
            body=body,
            headers=headers,
        )

    def _token_request(self, body: Mapping[str, object]) -> dict[str, object]:
        value = self._request_json(
            "POST",
            "/connections/token",
            body=body,
            authenticated=False,
        )
        token = value.get("token", value)
        if not isinstance(token, Mapping):
            raise ValueError("Astronomy Cloud returned an invalid token response.")
        return dict(token)

    def _access_token(self, *, force_refresh: bool) -> str:
        with self._credential_lock, self._refresh_lock:
            self._credentials_loaded = False
            self._load_credentials()
            credentials = self._credentials
            if credentials is None:
                raise AuthenticationRequiredError(
                    "This connector is not paired with Astronomy Cloud.",
                )
            if (
                not force_refresh
                and credentials.expires_at
                > datetime.now(timezone.utc) + _REFRESH_WINDOW
            ):
                return credentials.access_token
            value = self._token_request(
                {
                    "grantType": "refresh_token",
                    "refreshToken": credentials.refresh_token,
                },
            )
            refreshed = Credentials.from_token_json(value)
            self._save_credentials(refreshed)
            return refreshed.access_token

    def _load_credentials(self) -> None:
        if self._credentials_loaded:
            return
        stored = self._credential_store.read(self._credential_identity)
        if stored is None:
            self._credentials = None
            self._credentials_loaded = True
            return
        try:
            value = json.loads(stored)
            if not isinstance(value, Mapping):
                raise ValueError
            self._credentials = Credentials.from_stored_json(value)
        except (json.JSONDecodeError, ValueError, TypeError) as error:
            raise AuthenticationRequiredError(
                "Stored connector credentials are invalid; pair the connector again.",
            ) from error
        self._credentials_loaded = True

    def _save_credentials(self, credentials: Credentials) -> None:
        serialized = json.dumps(
            credentials.to_json(),
            ensure_ascii=False,
            separators=(",", ":"),
        )
        self._credential_store.write(self._credential_identity, serialized)
        self._credentials = credentials
        self._credentials_loaded = True
        self._capabilities_cache = None

    def _resolve_url(self, route: str) -> str:
        parsed = urlparse(route)
        if parsed.scheme in {"http", "https"}:
            return route
        relative = route if route.startswith("/") else f"/{route}"
        base_path = urlparse(self.base_url).path.rstrip("/")
        if base_path.endswith(_API_PREFIX):
            if relative.startswith(f"{_API_PREFIX}/"):
                relative = relative[len(_API_PREFIX) :]
        elif not relative.startswith(f"{_API_PREFIX}/") and relative != _API_PREFIX:
            relative = f"{_API_PREFIX}{relative}"
        return f"{self.base_url.rstrip('/')}{relative}"

    @staticmethod
    def _is_transient(error: Exception) -> bool:
        return (isinstance(error, ApiError) and error.transient) or isinstance(
            error,
            (
                requests.ConnectionError,
                requests.Timeout,
                TimeoutError,
                OSError,
            ),
        )

    @staticmethod
    def _result(transfer: TransferRecord) -> UploadResult:
        if transfer.asset_id is None:
            raise ValueError("A completed transfer has no asset.")
        return UploadResult(
            transfer_id=transfer.id,
            state=transfer.state,
            asset_id=transfer.asset_id,
            inspection_job_id=transfer.inspection_job_id,
            deduplicated=transfer.deduplicated,
            project_id=transfer.destination.project_id
            if transfer.destination
            else None,
            session_id=transfer.destination.session_id
            if transfer.destination
            else None,
        )

    def _completed_result(self, transfer: TransferRecord) -> UploadResult:
        result = self._result(transfer)
        if transfer.candidate.delete_source_on_completion:
            try:
                Path(transfer.candidate.file_path).unlink()
            except FileNotFoundError:
                pass
            except OSError:
                self._logger.warning("transfer.source_cleanup_deferred")
        return result


def _normalize_base_url(value: str) -> str:
    parsed = urlparse(value.strip())
    if parsed.scheme not in {"http", "https"} or not parsed.netloc:
        raise ValueError(
            "The Astronomy Cloud base URL must be an absolute HTTP(S) URL."
        )
    return value.strip().rstrip("/")


def _ingestion_selection(
    batch_id: str | None,
    stream_key: str | None,
) -> dict[str, str] | None:
    if batch_id is not None and stream_key is not None:
        raise ValueError(
            "Choose either an ingestion batch or an ingestion stream, not both."
        )
    if batch_id is not None:
        normalized = batch_id.strip()
        if not normalized or len(normalized) > 191:
            raise ValueError("The ingestion batch identifier is invalid.")
        return {"batchId": normalized}
    if stream_key is not None:
        normalized = stream_key.strip()
        if not normalized or len(normalized) > 512:
            raise ValueError("The ingestion stream key is invalid.")
        return {"streamKey": normalized}
    return None


def _optional_integer(value: object) -> int | None:
    if isinstance(value, bool) or not isinstance(value, (int, str)):
        return None
    try:
        return int(value)
    except ValueError:
        return None


def _validated_enum(
    value: ProjectKind | FrameType | str | None,
    enum_type: type[ProjectKind] | type[FrameType],
) -> str | None:
    resolved = enum_value(value)
    if resolved is None:
        return None
    try:
        return enum_type(resolved.strip().upper()).value
    except ValueError as error:
        raise ValueError(f"Unsupported {enum_type.__name__} value.") from error


def _safe_error_code(error: Exception) -> str:
    if isinstance(error, ApiError) and error.code:
        return error.code[:128].upper()
    if isinstance(error, SourceChangedError):
        return "SOURCE_CHANGED"
    if isinstance(error, FileNotFoundError):
        return "SOURCE_UNAVAILABLE"
    if isinstance(error, PermissionError):
        return "SOURCE_ACCESS_DENIED"
    if isinstance(error, OSError):
        return "IO_ERROR"
    if isinstance(error, ValueError):
        return "INVALID_RESPONSE"
    return "UNEXPECTED_ERROR"
