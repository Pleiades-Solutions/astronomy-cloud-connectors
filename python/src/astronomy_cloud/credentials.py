from __future__ import annotations

import hashlib
from typing import Protocol

import keyring
from keyring.errors import KeyringError, PasswordDeleteError

from .errors import CredentialStoreError


class CredentialStore(Protocol):
    def read(self, key: str) -> str | None: ...

    def write(self, key: str, value: str) -> None: ...

    def delete(self, key: str) -> None: ...


class KeyringCredentialStore:
    def __init__(self, service_name: str = "AstronomyCloud.Connectors.Python") -> None:
        self._service_name = service_name

    def read(self, key: str) -> str | None:
        try:
            return keyring.get_password(self._service_name, self._safe_key(key))
        except KeyringError as error:
            raise CredentialStoreError(
                "The system credential store could not be read.",
            ) from error

    def write(self, key: str, value: str) -> None:
        try:
            keyring.set_password(self._service_name, self._safe_key(key), value)
        except KeyringError as error:
            raise CredentialStoreError(
                "The system credential store could not be updated.",
            ) from error

    def delete(self, key: str) -> None:
        try:
            keyring.delete_password(self._service_name, self._safe_key(key))
        except PasswordDeleteError:
            return
        except KeyringError as error:
            raise CredentialStoreError(
                "The system credential store could not be updated.",
            ) from error

    @staticmethod
    def _safe_key(key: str) -> str:
        return hashlib.sha256(key.encode("utf-8")).hexdigest()


class MemoryCredentialStore:
    def __init__(self) -> None:
        self._values: dict[str, str] = {}

    def read(self, key: str) -> str | None:
        return self._values.get(key)

    def write(self, key: str, value: str) -> None:
        self._values[key] = value

    def delete(self, key: str) -> None:
        self._values.pop(key, None)
