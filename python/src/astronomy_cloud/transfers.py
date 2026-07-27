from __future__ import annotations

import hashlib
import json
import math
import mimetypes
import os
import sqlite3
import stat
import threading
import uuid
from dataclasses import dataclass, replace
from datetime import datetime, timezone
from pathlib import Path
from typing import Mapping

from .errors import SourceChangedError
from .models import (
    ImportDestination,
    ImportSource,
    JsonValue,
    PreparedUpload,
    TransferState,
    TransferStatus,
    datetime_wire,
    normalize_path_fragment,
    parse_datetime,
)


_MEDIA_TYPES = {
    ".avi": "video/x-msvideo",
    ".ser": "application/x-ser",
    ".fit": "image/fits",
    ".fits": "image/fits",
    ".fts": "image/fits",
    ".xisf": "application/x-xisf",
    ".tif": "image/tiff",
    ".tiff": "image/tiff",
}
_CAPTURE_BASE_KEYS = (
    "cameraModel",
    "bayerPattern",
    "colorFormat",
    "exposureSeconds",
    "gain",
    "temperatureCelsius",
    "binning",
    "capturedAt",
    "captureSoftware",
)
_CAPTURE_OPTIONAL_KEYS = (
    "startX",
    "startY",
    "cameraOffset",
    "readMode",
    "sensorMode",
    "bitDepth",
    "fitsBitpix",
    "masterDarkBiasState",
)


def assert_unlinked_path(path: str | os.PathLike[str]) -> Path:
    candidate = Path(path).expanduser()
    if candidate.drive and not candidate.is_absolute():
        raise ValueError("Drive-relative upload paths are not accepted.")

    if candidate.is_absolute():
        current = Path(candidate.anchor)
        parts = candidate.parts[1:]
    else:
        current = Path.cwd()
        parts = candidate.parts

    for part in parts:
        if part in ("", "."):
            continue
        if part == "..":
            current = current.parent
            continue
        current /= part
        try:
            metadata = current.lstat()
        except OSError as error:
            raise ValueError(
                "Every upload source path component must be accessible."
            ) from error
        file_attributes = getattr(metadata, "st_file_attributes", 0)
        reparse_point = getattr(
            stat,
            "FILE_ATTRIBUTE_REPARSE_POINT",
            0x400,
        )
        if stat.S_ISLNK(metadata.st_mode) or file_attributes & reparse_point:
            raise ValueError(
                "Symbolic links and filesystem reparse points are not "
                "accepted as upload sources."
            )

    return candidate


@dataclass(frozen=True, slots=True)
class FileSnapshot:
    byte_size: int
    modified_ns: int
    device: int
    inode: int

    @classmethod
    def capture(cls, path: Path) -> "FileSnapshot":
        stat = path.stat()
        if not path.is_file():
            raise ValueError("The source must be a regular file.")
        return cls(
            byte_size=stat.st_size,
            modified_ns=stat.st_mtime_ns,
            device=stat.st_dev,
            inode=stat.st_ino,
        )

    def assert_unchanged(self, path: Path) -> None:
        current = self.capture(path)
        if current != self:
            raise SourceChangedError("The source changed while it was being read.")


@dataclass(frozen=True, slots=True)
class UploadCandidate:
    file_path: str
    source_key: str
    source_type: str
    relative_path: str
    name: str
    byte_size: int
    modified_ns: int
    modified_at: datetime
    media_type: str
    capture_metadata: Mapping[str, JsonValue] | None
    target_name: str | None
    project_kind: str | None
    observed_at: datetime | None
    frame_type: str | None
    sidecar_metadata: Mapping[str, JsonValue] | None
    destination: ImportDestination | None
    delete_source_on_completion: bool = False

    @classmethod
    def from_file(
        cls,
        path: str | os.PathLike[str],
        *,
        source_key: str,
        source_type: str,
        relative_path: str | os.PathLike[str] | None = None,
        name: str | None = None,
        media_type: str | None = None,
        capture_metadata: Mapping[str, JsonValue] | None = None,
        target_name: str | None = None,
        project_kind: str | None = None,
        observed_at: datetime | None = None,
        frame_type: str | None = None,
        sidecar_metadata: Mapping[str, JsonValue] | None = None,
        destination: ImportDestination | None = None,
        delete_source_on_completion: bool = False,
    ) -> "UploadCandidate":
        unresolved = assert_unlinked_path(path)
        resolved = unresolved.resolve(strict=True)
        snapshot = FileSnapshot.capture(resolved)
        resolved_name = (name or resolved.name).strip()
        if not resolved_name or "/" in resolved_name or "\\" in resolved_name:
            raise ValueError("The upload name must be a file name.")
        normalized_relative = normalize_path_fragment(relative_path or resolved_name)
        modified_at = datetime.fromtimestamp(
            snapshot.modified_ns / 1_000_000_000,
            tz=timezone.utc,
        )
        normalized_capture_metadata = _normalize_capture_metadata(capture_metadata)
        _assert_json_mapping(sidecar_metadata, scalar_values=True)
        guessed_media_type = (
            media_type
            or _MEDIA_TYPES.get(resolved.suffix.lower())
            or mimetypes.guess_type(resolved_name)[0]
            or "application/octet-stream"
        )
        if len(source_key) > 4_096:
            raise ValueError("The stable source key cannot exceed 4096 characters.")
        if not source_key:
            raise ValueError("A stable source key is required.")
        return cls(
            file_path=str(resolved),
            source_key=source_key,
            source_type=source_type,
            relative_path=normalized_relative,
            name=resolved_name,
            byte_size=snapshot.byte_size,
            modified_ns=snapshot.modified_ns,
            modified_at=modified_at,
            media_type=guessed_media_type,
            capture_metadata=normalized_capture_metadata,
            target_name=target_name.strip() if target_name else None,
            project_kind=project_kind,
            observed_at=observed_at or modified_at,
            frame_type=frame_type,
            sidecar_metadata=dict(sidecar_metadata) if sidecar_metadata else None,
            destination=destination,
            delete_source_on_completion=delete_source_on_completion,
        )

    @property
    def revision_key(self) -> str:
        payload = {
            "sourceType": self.source_type,
            "sourceKey": self.source_key,
            "byteSize": self.byte_size,
            "modifiedNs": self.modified_ns,
            "metadata": self.metadata_key,
            "deleteSourceOnCompletion": self.delete_source_on_completion,
        }
        return hashlib.sha256(_canonical_json(payload).encode("utf-8")).hexdigest()

    @property
    def metadata_key(self) -> str:
        payload = {
            "captureMetadata": self.capture_metadata,
            "targetName": self.target_name,
            "projectKind": self.project_kind,
            "observedAt": datetime_wire(self.observed_at),
            "frameType": self.frame_type,
            "sidecarMetadata": dict(sorted(self.sidecar_metadata.items()))
            if self.sidecar_metadata
            else None,
            "destination": self.destination.to_json() if self.destination else None,
            "deleteSourceOnCompletion": self.delete_source_on_completion,
        }
        return hashlib.sha256(_canonical_json(payload).encode("utf-8")).hexdigest()

    def snapshot(self) -> FileSnapshot:
        return FileSnapshot.capture(Path(self.file_path))

    def assert_matches(self, snapshot: FileSnapshot) -> None:
        if (
            snapshot.byte_size != self.byte_size
            or snapshot.modified_ns != self.modified_ns
        ):
            raise SourceChangedError("The source changed before it could be uploaded.")

    def to_source(self, checksum_sha256: str) -> ImportSource:
        return ImportSource(
            key=self.source_key,
            type=self.source_type,
            relative_path=self.relative_path,
            name=self.name,
            byte_size=self.byte_size,
            checksum_sha256=checksum_sha256,
            modified_at=self.modified_at,
            media_type=self.media_type,
            capture_metadata=self.capture_metadata,
            target_name=self.target_name,
            project_kind=self.project_kind,
            observed_at=self.observed_at,
            frame_type=self.frame_type,
            sidecar_metadata=self.sidecar_metadata,
        )

    def to_json(self) -> dict[str, JsonValue]:
        return {
            "filePath": self.file_path,
            "sourceKey": self.source_key,
            "sourceType": self.source_type,
            "relativePath": self.relative_path,
            "name": self.name,
            "byteSize": self.byte_size,
            "modifiedNs": self.modified_ns,
            "modifiedAt": datetime_wire(self.modified_at),
            "mediaType": self.media_type,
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
            "destination": self.destination.to_json() if self.destination else None,
            "deleteSourceOnCompletion": self.delete_source_on_completion,
        }

    @classmethod
    def from_json(cls, value: Mapping[str, object]) -> "UploadCandidate":
        destination_value = value.get("destination")
        destination = None
        if isinstance(destination_value, Mapping):
            destination = ImportDestination(
                project_id=_optional_string(destination_value.get("projectId")),
                session_id=_optional_string(destination_value.get("sessionId")),
            )
        return cls(
            file_path=_required_string(value.get("filePath")),
            source_key=_required_string(value.get("sourceKey")),
            source_type=_required_string(value.get("sourceType")),
            relative_path=_required_string(value.get("relativePath")),
            name=_required_string(value.get("name")),
            byte_size=_required_integer(value.get("byteSize")),
            modified_ns=_required_integer(value.get("modifiedNs")),
            modified_at=_required_datetime(value.get("modifiedAt")),
            media_type=_required_string(value.get("mediaType")),
            capture_metadata=_mapping(value.get("captureMetadata")),
            target_name=_optional_string(value.get("targetName")),
            project_kind=_optional_string(value.get("projectKind")),
            observed_at=_optional_datetime(value.get("observedAt")),
            frame_type=_optional_string(value.get("frameType")),
            sidecar_metadata=_mapping(value.get("sidecarMetadata")),
            destination=destination,
            delete_source_on_completion=bool(
                value.get("deleteSourceOnCompletion", False)
            ),
        )


@dataclass(frozen=True, slots=True)
class TransferRecord:
    id: str
    revision_key: str
    candidate: UploadCandidate
    state: TransferState
    checksum_sha256: str | None
    upload: PreparedUpload | None
    asset_id: str | None
    inspection_job_id: str | None
    deduplicated: bool
    destination: ImportDestination | None
    attempts: int
    next_attempt_at: datetime | None
    error_code: str | None
    created_at: datetime
    updated_at: datetime
    version: int

    def to_payload(self) -> str:
        value = {
            "id": self.id,
            "revisionKey": self.revision_key,
            "candidate": self.candidate.to_json(),
            "state": self.state.value,
            "checksumSha256": self.checksum_sha256,
            "upload": self.upload.to_json() if self.upload else None,
            "assetId": self.asset_id,
            "inspectionJobId": self.inspection_job_id,
            "deduplicated": self.deduplicated,
            "destination": self.destination.to_json() if self.destination else None,
            "attempts": self.attempts,
            "nextAttemptAt": datetime_wire(self.next_attempt_at),
            "errorCode": self.error_code,
            "createdAt": datetime_wire(self.created_at),
            "updatedAt": datetime_wire(self.updated_at),
            "version": self.version,
        }
        return _canonical_json(value)

    @classmethod
    def from_payload(cls, payload: str, version: int) -> "TransferRecord":
        value = json.loads(payload)
        if not isinstance(value, Mapping):
            raise ValueError("A persisted transfer is invalid.")
        upload_value = value.get("upload")
        destination_value = value.get("destination")
        destination = None
        if isinstance(destination_value, Mapping):
            destination = ImportDestination(
                project_id=_optional_string(destination_value.get("projectId")),
                session_id=_optional_string(destination_value.get("sessionId")),
            )
        candidate_value = value.get("candidate")
        if not isinstance(candidate_value, Mapping):
            raise ValueError("A persisted transfer candidate is invalid.")
        return cls(
            id=_required_string(value.get("id")),
            revision_key=_required_string(value.get("revisionKey")),
            candidate=UploadCandidate.from_json(candidate_value),
            state=TransferState(_required_string(value.get("state"))),
            checksum_sha256=_optional_string(value.get("checksumSha256")),
            upload=PreparedUpload.from_json(upload_value)
            if isinstance(upload_value, Mapping)
            else None,
            asset_id=_optional_string(value.get("assetId")),
            inspection_job_id=_optional_string(value.get("inspectionJobId")),
            deduplicated=bool(value.get("deduplicated", False)),
            destination=destination,
            attempts=_required_integer(value.get("attempts")),
            next_attempt_at=_optional_datetime(value.get("nextAttemptAt")),
            error_code=_optional_string(value.get("errorCode")),
            created_at=_required_datetime(value.get("createdAt")),
            updated_at=_required_datetime(value.get("updatedAt")),
            version=version,
        )


class SqliteTransferStore:
    def __init__(self, database_path: str | os.PathLike[str]) -> None:
        self.database_path = Path(database_path).expanduser().resolve()
        self._lock = threading.RLock()
        self._initialized = False

    def initialize(self) -> None:
        with self._lock:
            if self._initialized:
                return
            self.database_path.parent.mkdir(parents=True, exist_ok=True)
            with self._connect() as connection:
                connection.executescript(
                    """
                    PRAGMA journal_mode = WAL;
                    PRAGMA synchronous = FULL;
                    CREATE TABLE IF NOT EXISTS connector_transfers (
                        id TEXT PRIMARY KEY,
                        revision_key TEXT NOT NULL UNIQUE,
                        source_type TEXT NOT NULL,
                        source_key TEXT NOT NULL,
                        checksum_sha256 TEXT NULL,
                        state TEXT NOT NULL,
                        next_attempt_at TEXT NULL,
                        payload_json TEXT NOT NULL,
                        version INTEGER NOT NULL DEFAULT 0,
                        created_at TEXT NOT NULL,
                        updated_at TEXT NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS connector_transfers_ready
                        ON connector_transfers(state, next_attempt_at, created_at);
                    CREATE INDEX IF NOT EXISTS connector_transfers_content
                        ON connector_transfers(
                            source_type,
                            source_key,
                            checksum_sha256,
                            state
                        );
                    """,
                )
            self._initialized = True
            self.recover_interrupted()
            self.cleanup_completed_sources()

    def enqueue(
        self,
        candidate: UploadCandidate,
        *,
        revision_key: str | None = None,
    ) -> TransferRecord:
        self.initialize()
        now = datetime.now(timezone.utc)
        record = TransferRecord(
            id=uuid.uuid4().hex,
            revision_key=revision_key or candidate.revision_key,
            candidate=candidate,
            state=TransferState.PENDING,
            checksum_sha256=None,
            upload=None,
            asset_id=None,
            inspection_job_id=None,
            deduplicated=False,
            destination=None,
            attempts=0,
            next_attempt_at=None,
            error_code=None,
            created_at=now,
            updated_at=now,
            version=0,
        )
        with self._lock, self._connect() as connection:
            cursor = connection.execute(
                """
                INSERT INTO connector_transfers (
                    id, revision_key, source_type, source_key, checksum_sha256,
                    state, next_attempt_at, payload_json, version, created_at, updated_at
                ) VALUES (?, ?, ?, ?, NULL, ?, NULL, ?, 0, ?, ?)
                ON CONFLICT(revision_key) DO NOTHING
                """,
                (
                    record.id,
                    record.revision_key,
                    candidate.source_type,
                    candidate.source_key,
                    record.state.value,
                    record.to_payload(),
                    datetime_wire(now),
                    datetime_wire(now),
                ),
            )
            if cursor.rowcount == 1:
                return record
            row = connection.execute(
                """
                SELECT payload_json, version
                FROM connector_transfers
                WHERE revision_key = ?
                """,
                (record.revision_key,),
            ).fetchone()
        if row is None:
            raise RuntimeError("The transfer could not be persisted.")
        return TransferRecord.from_payload(row[0], row[1])

    def get(self, transfer_id: str) -> TransferRecord | None:
        self.initialize()
        with self._lock, self._connect() as connection:
            row = connection.execute(
                """
                SELECT payload_json, version
                FROM connector_transfers
                WHERE id = ?
                """,
                (transfer_id,),
            ).fetchone()
        return TransferRecord.from_payload(row[0], row[1]) if row else None

    def save(self, record: TransferRecord) -> TransferRecord:
        self.initialize()
        saved = replace(
            record,
            updated_at=datetime.now(timezone.utc),
            version=record.version + 1,
        )
        with self._lock, self._connect() as connection:
            cursor = connection.execute(
                """
                UPDATE connector_transfers
                SET state = ?,
                    next_attempt_at = ?,
                    checksum_sha256 = ?,
                    payload_json = ?,
                    version = ?,
                    updated_at = ?
                WHERE id = ? AND version = ?
                """,
                (
                    saved.state.value,
                    datetime_wire(saved.next_attempt_at),
                    saved.checksum_sha256,
                    saved.to_payload(),
                    saved.version,
                    datetime_wire(saved.updated_at),
                    saved.id,
                    record.version,
                ),
            )
            if cursor.rowcount != 1:
                raise RuntimeError("The transfer changed concurrently.")
        return saved

    def due(
        self,
        *,
        include_failed: bool = False,
        source_type: str | None = None,
    ) -> list[TransferRecord]:
        self.initialize()
        states = [TransferState.PENDING.value, TransferState.RETRY.value]
        if include_failed:
            states.append(TransferState.FAILED.value)
        placeholders = ", ".join("?" for _ in states)
        now = datetime_wire(datetime.now(timezone.utc))
        source_filter = " AND source_type = ?" if source_type is not None else ""
        parameters: tuple[object, ...] = (*states, now)
        if source_type is not None:
            parameters = (*parameters, source_type)
        with self._lock, self._connect() as connection:
            rows = connection.execute(
                f"""
                SELECT payload_json, version
                FROM connector_transfers
                WHERE state IN ({placeholders})
                  AND (next_attempt_at IS NULL OR next_attempt_at <= ?)
                  {source_filter}
                ORDER BY created_at ASC
                """,
                parameters,
            ).fetchall()
        return [TransferRecord.from_payload(row[0], row[1]) for row in rows]

    def status(self, *, source_type: str | None = None) -> TransferStatus:
        self.initialize()
        where = " WHERE source_type = ?" if source_type is not None else ""
        parameters: tuple[object, ...] = (
            (source_type,) if source_type is not None else ()
        )
        with self._lock, self._connect() as connection:
            rows = connection.execute(
                f"""
                SELECT state, COUNT(*)
                FROM connector_transfers
                {where}
                GROUP BY state
                """,
                parameters,
            ).fetchall()
        counts = {state: count for state, count in rows}
        active = sum(
            counts.get(state.value, 0)
            for state in (
                TransferState.HASHING,
                TransferState.PREPARING,
                TransferState.UPLOADING,
                TransferState.FINALIZING,
            )
        )
        return TransferStatus(
            pending=counts.get(TransferState.PENDING.value, 0),
            active=active,
            retrying=counts.get(TransferState.RETRY.value, 0),
            completed=counts.get(TransferState.COMPLETED.value, 0),
            failed=counts.get(TransferState.FAILED.value, 0),
            superseded=counts.get(TransferState.SUPERSEDED.value, 0),
        )

    def recover_interrupted(self) -> int:
        if not self._initialized:
            return 0
        intermediate = tuple(
            state.value
            for state in (
                TransferState.HASHING,
                TransferState.PREPARING,
                TransferState.UPLOADING,
                TransferState.FINALIZING,
            )
        )
        placeholders = ", ".join("?" for _ in intermediate)
        recovered = 0
        with self._lock, self._connect() as connection:
            rows = connection.execute(
                f"""
                SELECT payload_json, version
                FROM connector_transfers
                WHERE state IN ({placeholders})
                """,
                intermediate,
            ).fetchall()
            for payload, version in rows:
                record = TransferRecord.from_payload(payload, version)
                recovered_record = replace(
                    record,
                    state=TransferState.RETRY,
                    next_attempt_at=None,
                    error_code="PROCESS_INTERRUPTED",
                )
                try:
                    self.save(recovered_record)
                except RuntimeError:
                    continue
                recovered += 1
        return recovered

    def cleanup_completed_sources(self) -> int:
        if not self._initialized:
            return 0
        with self._lock, self._connect() as connection:
            rows = connection.execute(
                """
                SELECT payload_json, version
                FROM connector_transfers
                WHERE state = 'COMPLETED'
                """,
            ).fetchall()
        removed = 0
        for payload, version in rows:
            record = TransferRecord.from_payload(payload, version)
            if not record.candidate.delete_source_on_completion:
                continue
            try:
                Path(record.candidate.file_path).unlink()
                removed += 1
            except FileNotFoundError:
                continue
            except OSError:
                continue
        return removed

    def _connect(self) -> sqlite3.Connection:
        connection = sqlite3.connect(self.database_path, timeout=30)
        connection.execute("PRAGMA busy_timeout = 30000")
        return connection


def default_source_key(path: Path, source_type: str) -> str:
    digest = hashlib.sha256(os.fsencode(str(path.resolve()))).hexdigest()
    return f"{source_type.lower()}:{digest}"


def checksum_sha256(path: Path, snapshot: FileSnapshot) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as source:
        while block := source.read(1024 * 1024):
            digest.update(block)
    snapshot.assert_unchanged(path)
    return digest.hexdigest()


def _canonical_json(value: object) -> str:
    return json.dumps(
        value,
        ensure_ascii=False,
        allow_nan=False,
        sort_keys=True,
        separators=(",", ":"),
    )


def _assert_json_mapping(
    value: Mapping[str, JsonValue] | None,
    *,
    scalar_values: bool = False,
) -> None:
    if value is None:
        return
    if any(not isinstance(key, str) for key in value):
        raise ValueError("Metadata keys must be strings.")
    if scalar_values and any(
        item is not None and not isinstance(item, (str, bool, int, float))
        for item in value.values()
    ):
        raise ValueError("Sidecar metadata values must be JSON scalars.")
    if scalar_values and any(
        isinstance(item, float) and not math.isfinite(item) for item in value.values()
    ):
        raise ValueError("Sidecar metadata numbers must be finite.")
    if scalar_values and any(
        isinstance(item, str) and len(item) > 2_048 for item in value.values()
    ):
        raise ValueError("Sidecar metadata strings cannot exceed 2048 characters.")
    _canonical_json(dict(value))


def _normalize_capture_metadata(
    value: Mapping[str, JsonValue] | None,
) -> Mapping[str, JsonValue] | None:
    if value is None:
        return None
    _assert_json_mapping(value)
    allowed = frozenset((*_CAPTURE_BASE_KEYS, *_CAPTURE_OPTIONAL_KEYS))
    unknown = sorted(set(value).difference(allowed))
    if unknown:
        raise ValueError("Capture metadata contains unsupported keys.")
    normalized: dict[str, JsonValue] = {
        key: value.get(key) for key in _CAPTURE_BASE_KEYS
    }
    for key in _CAPTURE_OPTIONAL_KEYS:
        if key in value:
            normalized[key] = value[key]
    _nullable_string(normalized, "cameraModel", 255)
    _nullable_string(normalized, "colorFormat", 64)
    _nullable_string(normalized, "binning", 32)
    _nullable_string(normalized, "captureSoftware", 255)
    _nullable_string(normalized, "readMode", 128)
    _nullable_enum(normalized, "bayerPattern", {"RGGB", "GRBG", "GBRG", "BGGR"})
    _nullable_enum(
        normalized,
        "sensorMode",
        {"OSC", "MONO", "COLOR", "RAW_MOSAIC", "UNKNOWN"},
    )
    _nullable_enum(
        normalized,
        "masterDarkBiasState",
        {"UNKNOWN", "CONTAINS_BIAS", "BIAS_SUBTRACTED"},
    )
    for key in ("exposureSeconds", "gain", "temperatureCelsius", "cameraOffset"):
        _nullable_number(normalized, key)
    exposure = normalized.get("exposureSeconds")
    if (
        isinstance(exposure, (int, float))
        and not isinstance(exposure, bool)
        and exposure < 0
    ):
        raise ValueError("Capture exposureSeconds cannot be negative.")
    for key in ("startX", "startY"):
        _nullable_integer(normalized, key, minimum=0)
    _nullable_integer(normalized, "bitDepth", minimum=1, maximum=64)
    bitpix = normalized.get("fitsBitpix")
    if bitpix is not None and bitpix not in {-64, -32, 8, 16, 32, 64}:
        raise ValueError("Capture fitsBitpix is invalid.")
    captured_at = normalized.get("capturedAt")
    if captured_at is not None:
        if not isinstance(captured_at, str):
            raise ValueError("Capture capturedAt must be an ISO-8601 string.")
        parsed = parse_datetime(captured_at)
        normalized["capturedAt"] = datetime_wire(parsed)
    _canonical_json(normalized)
    return normalized


def _nullable_string(
    value: Mapping[str, JsonValue],
    key: str,
    maximum: int,
) -> None:
    item = value.get(key)
    if item is not None and (not isinstance(item, str) or len(item.strip()) > maximum):
        raise ValueError(f"Capture {key} must be a string or null.")


def _nullable_enum(
    value: dict[str, JsonValue],
    key: str,
    allowed: set[str],
) -> None:
    item = value.get(key)
    if item is None:
        return
    if not isinstance(item, str) or item.upper() not in allowed:
        raise ValueError(f"Capture {key} is invalid.")
    value[key] = item.upper()


def _nullable_number(value: Mapping[str, JsonValue], key: str) -> None:
    item = value.get(key)
    if item is None:
        return
    if (
        isinstance(item, bool)
        or not isinstance(item, (int, float))
        or not math.isfinite(float(item))
    ):
        raise ValueError(f"Capture {key} must be a finite number or null.")


def _nullable_integer(
    value: Mapping[str, JsonValue],
    key: str,
    *,
    minimum: int,
    maximum: int | None = None,
) -> None:
    item = value.get(key)
    if item is None:
        return
    if isinstance(item, bool) or not isinstance(item, int) or item < minimum:
        raise ValueError(f"Capture {key} must be an integer or null.")
    if maximum is not None and item > maximum:
        raise ValueError(f"Capture {key} is outside the accepted range.")


def _mapping(value: object) -> Mapping[str, JsonValue] | None:
    if value is None:
        return None
    if not isinstance(value, Mapping):
        raise ValueError("A persisted metadata value is invalid.")
    return {str(key): item for key, item in value.items()}


def _required_string(value: object) -> str:
    if not isinstance(value, str) or not value:
        raise ValueError("A persisted transfer string is invalid.")
    return value


def _optional_string(value: object) -> str | None:
    return value if isinstance(value, str) and value else None


def _required_integer(value: object) -> int:
    if isinstance(value, bool) or not isinstance(value, (int, str)):
        raise ValueError("A persisted transfer integer is invalid.")
    return int(value)


def _required_datetime(value: object) -> datetime:
    if not isinstance(value, str):
        raise ValueError("A persisted transfer datetime is invalid.")
    parsed = parse_datetime(value)
    if parsed is None:
        raise ValueError("A persisted transfer datetime is invalid.")
    return parsed


def _optional_datetime(value: object) -> datetime | None:
    if value is None:
        return None
    return _required_datetime(value)
