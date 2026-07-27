from __future__ import annotations

from dataclasses import dataclass, field
from datetime import datetime, timezone
from enum import Enum
from pathlib import Path
from typing import Mapping, TypeAlias, Union


JsonValue: TypeAlias = Union[
    None,
    bool,
    int,
    float,
    str,
    list["JsonValue"],
    dict[str, "JsonValue"],
]


class ConnectionType(str, Enum):
    PYTHON_PACKAGE = "PYTHON_PACKAGE"
    ASTROPY_PACKAGE = "ASTROPY_PACKAGE"
    JUPYTER_EXTENSION = "JUPYTER_EXTENSION"
    DS9_PLUGIN = "DS9_PLUGIN"
    CARTA_PLUGIN = "CARTA_PLUGIN"
    SIRIL_PLUGIN = "SIRIL_PLUGIN"
    PIXINSIGHT_PLUGIN = "PIXINSIGHT_PLUGIN"


class ProjectKind(str, Enum):
    DEEP_SKY = "DEEP_SKY"
    PLANETARY = "PLANETARY"
    LUNAR = "LUNAR"
    SOLAR = "SOLAR"
    COMET = "COMET"
    ASTEROID = "ASTEROID"
    MOSAIC = "MOSAIC"


class FrameType(str, Enum):
    LIGHT = "LIGHT"
    DARK = "DARK"
    DARK_FLAT = "DARK_FLAT"
    FLAT = "FLAT"
    OFFSET = "OFFSET"
    MASTER_DARK = "MASTER_DARK"
    MASTER_DARK_FLAT = "MASTER_DARK_FLAT"
    MASTER_FLAT = "MASTER_FLAT"
    MASTER_OFFSET = "MASTER_OFFSET"
    VIDEO = "VIDEO"
    UNKNOWN = "UNKNOWN"


class TransferState(str, Enum):
    PENDING = "PENDING"
    HASHING = "HASHING"
    PREPARING = "PREPARING"
    UPLOADING = "UPLOADING"
    FINALIZING = "FINALIZING"
    RETRY = "RETRY"
    COMPLETED = "COMPLETED"
    FAILED = "FAILED"
    SUPERSEDED = "SUPERSEDED"


def connection_type_value(value: ConnectionType | str) -> str:
    if isinstance(value, ConnectionType):
        return value.value
    try:
        return ConnectionType(value.strip().upper()).value
    except (AttributeError, ValueError) as error:
        supported = ", ".join(item.value for item in ConnectionType)
        raise ValueError(
            f"Unsupported connector type. Expected one of: {supported}."
        ) from error


def enum_value(value: Enum | str | None) -> str | None:
    if value is None:
        return None
    return value.value if isinstance(value, Enum) else value


def parse_datetime(value: datetime | str | None) -> datetime | None:
    if value is None:
        return None
    if isinstance(value, datetime):
        parsed = value
    else:
        normalized = value.strip()
        if normalized.endswith("Z"):
            normalized = f"{normalized[:-1]}+00:00"
        parsed = datetime.fromisoformat(normalized)
    if parsed.tzinfo is None:
        raise ValueError("Datetime values must include a UTC offset.")
    return parsed.astimezone(timezone.utc)


def datetime_wire(value: datetime | None) -> str | None:
    if value is None:
        return None
    return value.astimezone(timezone.utc).isoformat().replace("+00:00", "Z")


@dataclass(frozen=True, slots=True)
class DeviceAuthorization:
    device_code: str
    user_code: str
    verification_uri: str
    verification_uri_complete: str | None
    expires_at: datetime
    interval_seconds: int = 5

    @classmethod
    def from_json(cls, value: Mapping[str, object]) -> "DeviceAuthorization":
        return cls(
            device_code=_required_string(value, "deviceCode"),
            user_code=_required_string(value, "userCode"),
            verification_uri=_required_string(value, "verificationUri"),
            verification_uri_complete=_optional_string(
                value, "verificationUriComplete"
            ),
            expires_at=_required_datetime(value, "expiresAt"),
            interval_seconds=max(1, _integer(value.get("intervalSeconds"), 5)),
        )


@dataclass(frozen=True, slots=True)
class Credentials:
    access_token: str
    refresh_token: str
    expires_at: datetime
    token_type: str = "Bearer"
    scope: str = ""

    @classmethod
    def from_token_json(
        cls,
        value: Mapping[str, object],
        now: datetime | None = None,
    ) -> "Credentials":
        current = now or datetime.now(timezone.utc)
        expires_in = max(30, _integer(value.get("expiresIn"), 3600))
        return cls(
            access_token=_required_string(value, "accessToken"),
            refresh_token=_required_string(value, "refreshToken"),
            expires_at=datetime.fromtimestamp(
                current.timestamp() + expires_in,
                tz=timezone.utc,
            ),
            token_type=_optional_string(value, "tokenType") or "Bearer",
            scope=_optional_string(value, "scope") or "",
        )

    def to_json(self) -> dict[str, JsonValue]:
        return {
            "accessToken": self.access_token,
            "refreshToken": self.refresh_token,
            "expiresAt": datetime_wire(self.expires_at),
            "tokenType": self.token_type,
            "scope": self.scope,
        }

    @classmethod
    def from_stored_json(cls, value: Mapping[str, object]) -> "Credentials":
        return cls(
            access_token=_required_string(value, "accessToken"),
            refresh_token=_required_string(value, "refreshToken"),
            expires_at=_required_datetime(value, "expiresAt"),
            token_type=_optional_string(value, "tokenType") or "Bearer",
            scope=_optional_string(value, "scope") or "",
        )


@dataclass(frozen=True, slots=True)
class ImportDestination:
    project_id: str | None = None
    session_id: str | None = None

    def to_json(self) -> dict[str, JsonValue]:
        return {
            "projectId": self.project_id,
            "sessionId": self.session_id,
        }


@dataclass(frozen=True, slots=True)
class ImportSource:
    key: str
    type: str
    relative_path: str
    name: str
    byte_size: int
    checksum_sha256: str
    modified_at: datetime | None = None
    media_type: str | None = None
    capture_metadata: Mapping[str, JsonValue] | None = None
    target_name: str | None = None
    project_kind: str | None = None
    observed_at: datetime | None = None
    frame_type: str | None = None
    sidecar_metadata: Mapping[str, JsonValue] | None = None

    def to_json(self) -> dict[str, JsonValue]:
        return {
            "key": self.key,
            "type": self.type,
            "relativePath": self.relative_path,
            "name": self.name,
            "byteSize": str(self.byte_size),
            "modifiedAt": datetime_wire(self.modified_at),
            "mediaType": self.media_type,
            "checksumSha256": self.checksum_sha256,
            "captureMetadata": dict(self.capture_metadata)
            if self.capture_metadata
            else None,
            "targetName": self.target_name,
            "projectKind": self.project_kind,
            "observedAt": datetime_wire(self.observed_at),
            "frameType": self.frame_type,
            "sidecarMetadata": dict(self.sidecar_metadata)
            if self.sidecar_metadata
            else None,
        }


@dataclass(frozen=True, slots=True)
class PreparedUpload:
    asset_id: str
    upload_id: str
    tus_url: str
    expected_bytes: int
    expires_at: datetime
    upload_token: str
    ingestion_batch_id: str | None = None
    headers: Mapping[str, str] = field(default_factory=dict)

    @classmethod
    def from_json(cls, value: Mapping[str, object]) -> "PreparedUpload":
        expected = value.get("expectedBytes")
        if isinstance(expected, bool) or not isinstance(expected, (str, int)):
            raise ValueError("The prepared upload length is invalid.")
        headers = value.get("headers")
        parsed_headers = (
            {str(key): str(item) for key, item in headers.items()}
            if isinstance(headers, Mapping)
            else {}
        )
        return cls(
            asset_id=_required_string(value, "assetId"),
            upload_id=_required_string(value, "uploadId"),
            tus_url=_required_string(value, "tusUrl"),
            expected_bytes=int(expected),
            expires_at=_required_datetime(value, "expiresAt"),
            upload_token=_required_string(value, "uploadToken"),
            ingestion_batch_id=_optional_string(value, "ingestionBatchId"),
            headers=parsed_headers,
        )

    def to_json(self) -> dict[str, JsonValue]:
        return {
            "assetId": self.asset_id,
            "uploadId": self.upload_id,
            "tusUrl": self.tus_url,
            "expectedBytes": str(self.expected_bytes),
            "expiresAt": datetime_wire(self.expires_at),
            "uploadToken": self.upload_token,
            "ingestionBatchId": self.ingestion_batch_id,
            "headers": dict(self.headers),
        }


@dataclass(frozen=True, slots=True)
class ImportPreparation:
    state: str
    deduplicated: bool
    destination: ImportDestination | None
    upload: PreparedUpload | None
    asset_id: str | None
    ingestion_batch_id: str | None

    @classmethod
    def from_json(cls, value: Mapping[str, object]) -> "ImportPreparation":
        destination_value = value.get("destination")
        destination = None
        if isinstance(destination_value, Mapping):
            destination = ImportDestination(
                project_id=_optional_string(destination_value, "projectId"),
                session_id=_optional_string(destination_value, "sessionId"),
            )
        upload_value = value.get("upload")
        return cls(
            state=_required_string(value, "state"),
            deduplicated=bool(value.get("deduplicated", False)),
            destination=destination,
            upload=PreparedUpload.from_json(upload_value)
            if isinstance(upload_value, Mapping)
            else None,
            asset_id=_optional_string(value, "assetId"),
            ingestion_batch_id=_optional_string(value, "ingestionBatchId"),
        )


@dataclass(frozen=True, slots=True)
class MultipartPart:
    part_number: int
    etag: str
    byte_size: int


@dataclass(frozen=True, slots=True)
class MultipartState:
    part_size: int
    part_count: int
    parts: tuple[MultipartPart, ...]
    storage_complete: bool
    expires_at: datetime

    @classmethod
    def from_json(cls, value: Mapping[str, object]) -> "MultipartState":
        raw_parts = value.get("parts")
        parts: list[MultipartPart] = []
        if isinstance(raw_parts, list):
            for raw in raw_parts:
                if not isinstance(raw, Mapping):
                    continue
                parts.append(
                    MultipartPart(
                        part_number=_integer(raw.get("partNumber"), 0),
                        etag=_optional_string(raw, "etag") or "",
                        byte_size=_integer(raw.get("byteSize"), 0),
                    ),
                )
        return cls(
            part_size=_integer(value.get("partSize"), 0),
            part_count=_integer(value.get("partCount"), 0),
            parts=tuple(parts),
            storage_complete=bool(value.get("storageComplete", False)),
            expires_at=_required_datetime(value, "expiresAt"),
        )


@dataclass(frozen=True, slots=True)
class ProjectSummary:
    id: str
    name: str
    kind: str
    target_name: str | None
    system_role: str | None

    @classmethod
    def from_json(cls, value: Mapping[str, object]) -> "ProjectSummary":
        return cls(
            id=_required_string(value, "id"),
            name=_required_string(value, "name"),
            kind=_required_string(value, "kind"),
            target_name=_optional_string(value, "targetName"),
            system_role=_optional_string(value, "systemRole"),
        )


@dataclass(frozen=True, slots=True)
class Capabilities:
    supported_extensions: frozenset[str]
    maximum_file_bytes: int | None
    direct_part_bytes: int | None
    maximum_parts: int | None
    connector_imports_configured: bool


@dataclass(frozen=True, slots=True)
class UploadResult:
    transfer_id: str
    state: TransferState
    asset_id: str
    inspection_job_id: str | None
    deduplicated: bool
    project_id: str | None
    session_id: str | None


@dataclass(frozen=True, slots=True)
class TransferStatus:
    pending: int
    active: int
    retrying: int
    completed: int
    failed: int
    superseded: int


def normalize_path_fragment(value: str | Path) -> str:
    normalized = str(value).replace("\\", "/").lstrip("/")
    if not normalized or normalized in {".", ".."}:
        raise ValueError("A non-empty relative path is required.")
    if any(part == ".." for part in normalized.split("/")):
        raise ValueError("Relative paths cannot traverse parent directories.")
    return normalized


def _required_string(value: Mapping[str, object], key: str) -> str:
    resolved = value.get(key)
    if not isinstance(resolved, str) or not resolved:
        raise ValueError(f"The Astronomy Cloud response is missing {key}.")
    return resolved


def _optional_string(value: Mapping[str, object], key: str) -> str | None:
    resolved = value.get(key)
    return resolved if isinstance(resolved, str) and resolved else None


def _required_datetime(value: Mapping[str, object], key: str) -> datetime:
    resolved = _required_string(value, key)
    parsed = parse_datetime(resolved)
    if parsed is None:
        raise ValueError(f"The Astronomy Cloud response is missing {key}.")
    return parsed


def _integer(value: object, default: int) -> int:
    if isinstance(value, bool):
        return default
    if isinstance(value, (int, str)):
        try:
            return int(value)
        except ValueError:
            return default
    return default
