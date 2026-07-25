from __future__ import annotations

import threading
import time
from collections.abc import Callable
from pathlib import Path
from typing import TYPE_CHECKING, BinaryIO

from .errors import ApiError
from .models import MultipartState, PreparedUpload
from .transfers import FileSnapshot

if TYPE_CHECKING:
    from .client import AstronomyCloudClient


_MINIMUM_PART_BYTES = 5 * 1024 * 1024
_MAXIMUM_PARTS = 10_000


class BandwidthLimiter:
    def __init__(self, bytes_per_second: int = 0) -> None:
        self._rate = max(0, bytes_per_second)
        self._lock = threading.Lock()
        self._available_at = time.monotonic()

    def wait(self, byte_count: int) -> None:
        if self._rate <= 0 or byte_count <= 0:
            return
        duration = byte_count / self._rate
        with self._lock:
            now = time.monotonic()
            start = max(now, self._available_at)
            self._available_at = start + duration
            delay = start - now
        if delay > 0:
            time.sleep(delay)


class SegmentReader:
    def __init__(
        self,
        path: Path,
        offset: int,
        byte_size: int,
        limiter: BandwidthLimiter,
    ) -> None:
        self._source: BinaryIO = path.open("rb")
        self._source.seek(offset)
        self._remaining = byte_size
        self._limiter = limiter

    def read(self, size: int = -1) -> bytes:
        if self._remaining <= 0:
            return b""
        requested = (
            self._remaining if size is None or size < 0 else min(size, self._remaining)
        )
        block = self._source.read(requested)
        if not block:
            raise OSError("The source ended before the multipart part was complete.")
        self._remaining -= len(block)
        self._limiter.wait(len(block))
        return block

    def close(self) -> None:
        self._source.close()


class DirectMultipartUploader:
    def __init__(
        self,
        client: "AstronomyCloudClient",
        *,
        bandwidth_limit_bps: int,
    ) -> None:
        self._client = client
        self._limiter = BandwidthLimiter(bandwidth_limit_bps)

    def upload(
        self,
        path: Path,
        upload: PreparedUpload,
        snapshot: FileSnapshot,
        *,
        progress: Callable[[int, int], None] | None = None,
    ) -> None:
        state = self._client.get_multipart_state(upload)
        self._validate_state(state, snapshot.byte_size)
        completed = {
            part.part_number: part
            for part in state.parts
            if self._valid_completed_part(
                part.part_number, part.byte_size, state, snapshot.byte_size
            )
        }
        uploaded_bytes = sum(part.byte_size for part in completed.values())
        if progress is not None:
            progress(uploaded_bytes, snapshot.byte_size)
        if not state.storage_complete:
            for part_number in range(1, state.part_count + 1):
                if part_number in completed:
                    continue
                offset = (part_number - 1) * state.part_size
                byte_size = min(state.part_size, snapshot.byte_size - offset)
                self._upload_part(
                    path,
                    upload,
                    part_number,
                    offset,
                    byte_size,
                )
                uploaded_bytes += byte_size
                snapshot.assert_unchanged(path)
                if progress is not None:
                    progress(
                        min(uploaded_bytes, snapshot.byte_size), snapshot.byte_size
                    )
        self._client.complete_multipart(upload)
        if progress is not None:
            progress(snapshot.byte_size, snapshot.byte_size)

    def _upload_part(
        self,
        path: Path,
        upload: PreparedUpload,
        part_number: int,
        offset: int,
        byte_size: int,
    ) -> None:
        last_error: ApiError | None = None
        for _ in range(4):
            signed_url = self._client.create_multipart_part_url(
                upload,
                part_number,
                byte_size,
            )
            try:
                self._client.put_presigned_part(
                    signed_url,
                    byte_size,
                    lambda: SegmentReader(
                        path,
                        offset,
                        byte_size,
                        self._limiter,
                    ),
                )
                return
            except ApiError as error:
                if error.status_code not in {401, 403}:
                    raise
                last_error = error
        raise last_error or RuntimeError("A multipart part could not be uploaded.")

    @staticmethod
    def _validate_state(state: MultipartState, file_size: int) -> None:
        if state.part_size <= 0 or state.part_count <= 0:
            raise ValueError("Astronomy Cloud returned an invalid multipart layout.")
        if state.part_count > _MAXIMUM_PARTS:
            raise ValueError("Astronomy Cloud returned too many multipart parts.")
        expected_count = (file_size + state.part_size - 1) // state.part_size
        if expected_count != state.part_count:
            raise ValueError("The multipart layout does not match the source length.")
        if state.part_count > 1 and state.part_size < _MINIMUM_PART_BYTES:
            raise ValueError("The multipart part size is below the storage minimum.")

    @staticmethod
    def _valid_completed_part(
        part_number: int,
        byte_size: int,
        state: MultipartState,
        file_size: int,
    ) -> bool:
        if part_number < 1 or part_number > state.part_count:
            return False
        offset = (part_number - 1) * state.part_size
        expected = min(state.part_size, file_size - offset)
        return byte_size == expected
