from __future__ import annotations


class AstronomyCloudError(Exception):
    """Base exception for the Astronomy Cloud connector."""


class ApiError(AstronomyCloudError):
    def __init__(
        self,
        status_code: int,
        code: str | None,
        message: str,
        retry_after: float | None = None,
    ) -> None:
        super().__init__(message)
        self.status_code = status_code
        self.code = code
        self.retry_after = retry_after

    @property
    def transient(self) -> bool:
        return self.status_code in {408, 425, 429} or self.status_code >= 500


class AuthenticationRequiredError(AstronomyCloudError):
    pass


class CredentialStoreError(AstronomyCloudError):
    pass


class SourceChangedError(AstronomyCloudError):
    pass


class UnsupportedFileError(AstronomyCloudError):
    pass


class TransferQueuedError(AstronomyCloudError):
    def __init__(
        self,
        transfer_id: str,
        code: str,
        retry_at: str | None,
    ) -> None:
        super().__init__("The transfer is saved and will resume on a later attempt.")
        self.transfer_id = transfer_id
        self.code = code
        self.retry_at = retry_at
