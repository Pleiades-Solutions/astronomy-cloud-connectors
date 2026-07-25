from __future__ import annotations

from collections.abc import Callable
from typing import Mapping

import requests

from .errors import ApiError
from .retry import is_transient_status, retry_after_seconds, retry_call


class HttpTransport:
    def __init__(
        self,
        *,
        user_agent: str,
        timeout: float,
        upload_timeout: float,
        maximum_attempts: int,
        session: requests.Session | None = None,
    ) -> None:
        self._session = session or requests.Session()
        self._owns_session = session is None
        self._timeout = timeout
        self._upload_timeout = upload_timeout
        self._maximum_attempts = maximum_attempts
        self._session.headers.setdefault("Accept", "application/json")
        self._session.headers.setdefault("User-Agent", user_agent)

    def close(self) -> None:
        if self._owns_session:
            self._session.close()

    def request_json(
        self,
        method: str,
        url: str,
        *,
        body: Mapping[str, object] | None = None,
        headers: Mapping[str, str] | None = None,
        timeout: float | None = None,
    ) -> dict[str, object]:
        response = self.request(
            method,
            url,
            body=body,
            headers=headers,
            timeout=timeout,
        )
        with response:
            if not response.content:
                return {}
            try:
                value = response.json()
            except requests.JSONDecodeError as error:
                raise ApiError(
                    response.status_code,
                    "INVALID_RESPONSE",
                    "Astronomy Cloud returned an invalid JSON response.",
                    retry_after_seconds(response),
                ) from error
            if not isinstance(value, dict):
                raise ApiError(
                    response.status_code,
                    "INVALID_RESPONSE",
                    "Astronomy Cloud returned an invalid JSON response.",
                    retry_after_seconds(response),
                )
            return value

    def request(
        self,
        method: str,
        url: str,
        *,
        body: Mapping[str, object] | None = None,
        headers: Mapping[str, str] | None = None,
        timeout: float | None = None,
        data_factory: Callable[[], object] | None = None,
    ) -> requests.Response:
        request_timeout = timeout if timeout is not None else self._timeout

        def send() -> requests.Response:
            data = data_factory() if data_factory is not None else None
            try:
                return self._session.request(
                    method,
                    url,
                    json=body,
                    data=data,
                    headers=dict(headers or {}),
                    timeout=request_timeout,
                    allow_redirects=False,
                )
            finally:
                close = getattr(data, "close", None)
                if callable(close):
                    close()

        response = retry_call(
            send,
            maximum_attempts=self._maximum_attempts,
            retry_result=lambda item: is_transient_status(item.status_code),
            result_delay=retry_after_seconds,
        )
        if not 200 <= response.status_code < 300:
            error = self._api_error(response)
            response.close()
            raise error
        return response

    def upload(
        self,
        url: str,
        *,
        byte_size: int,
        data_factory: Callable[[], object],
    ) -> None:
        response = self.request(
            "PUT",
            url,
            headers={
                "Content-Type": "application/octet-stream",
                "Content-Length": str(byte_size),
            },
            timeout=self._upload_timeout,
            data_factory=data_factory,
        )
        response.close()

    @staticmethod
    def _api_error(response: requests.Response) -> ApiError:
        code: str | None = None
        message = f"Astronomy Cloud returned HTTP {response.status_code}."
        try:
            payload = response.json()
        except (requests.JSONDecodeError, ValueError):
            payload = None
        if isinstance(payload, dict):
            error = payload.get("error")
            if isinstance(error, str):
                code = error
            elif isinstance(error, dict):
                raw_code = error.get("code")
                raw_message = error.get("message")
                code = raw_code if isinstance(raw_code, str) else code
                message = raw_message if isinstance(raw_message, str) else message
            raw_code = payload.get("code")
            if code is None and isinstance(raw_code, str):
                code = raw_code
            for key in ("errorDescription", "error_description", "message"):
                raw_message = payload.get(key)
                if isinstance(raw_message, str):
                    message = raw_message
                    break
        return ApiError(
            response.status_code,
            code,
            message,
            retry_after_seconds(response),
        )
