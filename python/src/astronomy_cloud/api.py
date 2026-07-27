from __future__ import annotations

import os
from datetime import datetime
from typing import Mapping

from .client import AstronomyCloudClient, DEFAULT_BASE_URL
from .models import (
    ConnectionType,
    FrameType,
    JsonValue,
    ProjectKind,
    UploadResult,
)


def upload_file(
    path: str | os.PathLike[str],
    *,
    client: AstronomyCloudClient | None = None,
    base_url: str = DEFAULT_BASE_URL,
    device_name: str | None = None,
    connection_type: ConnectionType | str | None = None,
    credential_key: str = "default",
    state_path: str | os.PathLike[str] | None = None,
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
    timeout: float = 120,
    upload_timeout: float = 900,
    max_attempts: int = 5,
    bandwidth_limit_bps: int = 0,
    _delete_source_on_completion: bool = False,
) -> UploadResult:
    owns_client = client is None
    resolved_client = client or AstronomyCloudClient(
        base_url,
        device_name=device_name,
        connection_type=connection_type or source_type or ConnectionType.PYTHON_PACKAGE,
        credential_key=credential_key,
        state_path=state_path,
        timeout=timeout,
        upload_timeout=upload_timeout,
        max_attempts=max_attempts,
        bandwidth_limit_bps=bandwidth_limit_bps,
    )
    try:
        return resolved_client.upload_file(
            path,
            source_type=source_type,
            source_key=source_key,
            relative_path=relative_path,
            name=name,
            media_type=media_type,
            target_name=target_name,
            project_kind=project_kind,
            observed_at=observed_at,
            frame_type=frame_type,
            capture_metadata=capture_metadata,
            sidecar_metadata=sidecar_metadata,
            project_id=project_id,
            session_id=session_id,
            ingestion_batch_id=ingestion_batch_id,
            ingestion_stream_key=ingestion_stream_key,
            _delete_source_on_completion=_delete_source_on_completion,
        )
    finally:
        if owns_client:
            resolved_client.close()
