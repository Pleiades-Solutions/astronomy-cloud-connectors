from __future__ import annotations

import random
import time
from datetime import datetime, timezone
from email.utils import parsedate_to_datetime
from typing import Callable, TypeVar

import requests


T = TypeVar("T")


TRANSIENT_STATUS_CODES = frozenset({408, 425, 429})


def is_transient_status(status_code: int) -> bool:
    return status_code in TRANSIENT_STATUS_CODES or status_code >= 500


def exponential_backoff(attempt: int) -> float:
    return min(300.0, float(2 ** min(max(attempt, 0), 8)))


def with_jitter(delay: float) -> float:
    return max(0.1, delay * random.uniform(0.75, 1.25))


def retry_after_seconds(response: requests.Response) -> float | None:
    value = response.headers.get("Retry-After")
    if not value:
        return None
    try:
        return min(900.0, max(1.0, float(value)))
    except ValueError:
        try:
            target = parsedate_to_datetime(value)
        except (TypeError, ValueError, OverflowError):
            return None
        if target.tzinfo is None:
            target = target.replace(tzinfo=timezone.utc)
        seconds = (target - datetime.now(timezone.utc)).total_seconds()
        return min(900.0, max(1.0, seconds))


def retry_call(
    operation: Callable[[], T],
    *,
    maximum_attempts: int,
    retry_result: Callable[[T], bool] | None = None,
    result_delay: Callable[[T], float | None] | None = None,
    retry_exceptions: tuple[type[BaseException], ...] = (
        requests.Timeout,
        requests.ConnectionError,
    ),
) -> T:
    attempts = max(1, maximum_attempts)
    for attempt in range(attempts):
        try:
            result = operation()
        except retry_exceptions:
            if attempt + 1 >= attempts:
                raise
            time.sleep(with_jitter(exponential_backoff(attempt)))
            continue
        if retry_result is None or not retry_result(result) or attempt + 1 >= attempts:
            return result
        delay = result_delay(result) if result_delay is not None else None
        close = getattr(result, "close", None)
        if callable(close):
            close()
        time.sleep(
            with_jitter(delay if delay is not None else exponential_backoff(attempt))
        )
    raise RuntimeError("Retry loop ended without a result.")
