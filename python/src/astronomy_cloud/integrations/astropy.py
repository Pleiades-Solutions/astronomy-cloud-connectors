from __future__ import annotations

import os
from datetime import datetime, timezone
from pathlib import Path
from typing import Mapping

from ..api import upload_file
from ..client import AstronomyCloudClient
from ..models import (
    ConnectionType,
    FrameType,
    JsonValue,
    ProjectKind,
    UploadResult,
    connection_type_value,
)


def upload_astropy(
    value: object,
    *,
    client: AstronomyCloudClient | None = None,
    name: str | None = None,
    source_type: ConnectionType | str = ConnectionType.ASTROPY_PACKAGE,
    source_key: str | None = None,
    relative_path: str | os.PathLike[str] | None = None,
    target_name: str | None = None,
    project_kind: ProjectKind | str | None = None,
    observed_at: datetime | str | None = None,
    frame_type: FrameType | str | None = None,
    capture_metadata: Mapping[str, JsonValue] | None = None,
    sidecar_metadata: Mapping[str, JsonValue] | None = None,
    project_id: str | None = None,
    session_id: str | None = None,
    **client_options: object,
) -> UploadResult:
    if isinstance(value, (str, os.PathLike)):
        return upload_file(
            value,
            client=client,
            connection_type=source_type,
            source_type=source_type,
            source_key=source_key,
            relative_path=relative_path,
            name=name,
            target_name=target_name,
            project_kind=project_kind,
            observed_at=observed_at,
            frame_type=frame_type,
            capture_metadata=capture_metadata,
            sidecar_metadata=sidecar_metadata,
            project_id=project_id,
            session_id=session_id,
            **client_options,
        )

    fits, CCDData, Table = _astropy_api()
    resolved_name = _fits_name(name)
    inferred = _infer_metadata(value, fits, CCDData)
    resolved_source_type = connection_type_value(source_type)
    resolved_source_key = (
        source_key
        or f"{resolved_source_type.lower()}:{type(value).__name__.lower()}:{resolved_name}"
    )
    owns_client = client is None
    resolved_client = client or AstronomyCloudClient(
        connection_type=source_type,
        **client_options,
    )
    materialized = resolved_client.create_spool_path(suffix=".fits")
    try:
        try:
            if isinstance(value, fits.HDUList):
                if len(value) and isinstance(value[0], fits.PrimaryHDU):
                    value.writeto(
                        materialized,
                        overwrite=True,
                        output_verify="exception",
                    )
                else:
                    fits.HDUList([fits.PrimaryHDU(), *value]).writeto(
                        materialized,
                        overwrite=True,
                        output_verify="exception",
                    )
            elif isinstance(value, fits.PrimaryHDU):
                fits.HDUList([value]).writeto(
                    materialized,
                    overwrite=True,
                    output_verify="exception",
                )
            elif isinstance(value, fits.hdu.base.ExtensionHDU):
                fits.HDUList([fits.PrimaryHDU(), value]).writeto(
                    materialized,
                    overwrite=True,
                    output_verify="exception",
                )
            elif isinstance(value, CCDData):
                value.write(materialized, format="fits", overwrite=True)
            elif isinstance(value, Table):
                value.write(materialized, format="fits", overwrite=True)
            else:
                raise TypeError(
                    "Expected a path, astropy.io.fits HDU/HDUList, CCDData, or Table.",
                )
        except Exception:
            try:
                materialized.unlink()
            except OSError:
                pass
            raise
        return upload_file(
            materialized,
            client=resolved_client,
            source_type=source_type,
            source_key=resolved_source_key,
            relative_path=relative_path or resolved_name,
            name=resolved_name,
            media_type="image/fits",
            target_name=target_name or inferred["target_name"],
            project_kind=project_kind,
            observed_at=observed_at or inferred["observed_at"],
            frame_type=frame_type or inferred["frame_type"],
            capture_metadata=capture_metadata or inferred["capture_metadata"],
            sidecar_metadata=sidecar_metadata,
            project_id=project_id,
            session_id=session_id,
            _delete_source_on_completion=True,
        )
    finally:
        if owns_client:
            resolved_client.close()


def upload_hdulist(value: object, **kwargs: object) -> UploadResult:
    return upload_astropy(value, **kwargs)


def upload_ccddata(value: object, **kwargs: object) -> UploadResult:
    return upload_astropy(value, **kwargs)


def upload_table(value: object, **kwargs: object) -> UploadResult:
    return upload_astropy(value, **kwargs)


def _astropy_api() -> tuple[object, type[object], type[object]]:
    try:
        from astropy.io import fits
        from astropy.nddata import CCDData
        from astropy.table import Table
    except ImportError as error:
        raise RuntimeError(
            "Install Astronomy Cloud with the 'astropy' extra.",
        ) from error
    return fits, CCDData, Table


def _fits_name(value: str | None) -> str:
    if value is None:
        return "astronomy-cloud.fits"
    resolved = Path(value).name
    if not resolved.lower().endswith((".fit", ".fits", ".fts")):
        resolved = f"{resolved}.fits"
    return resolved


def _infer_metadata(
    value: object,
    fits: object,
    ccddata_type: type[object],
) -> dict[str, object]:
    header = None
    if isinstance(value, fits.HDUList) and len(value):
        header = value[0].header
    elif isinstance(value, fits.hdu.base.ExtensionHDU) or isinstance(
        value,
        fits.PrimaryHDU,
    ):
        header = value.header
    elif isinstance(value, ccddata_type):
        header = getattr(value, "meta", None)
    if header is None:
        return {
            "target_name": None,
            "observed_at": None,
            "frame_type": None,
            "capture_metadata": None,
        }
    getter = getattr(header, "get", lambda _key, default=None: default)
    observed_at = _astropy_datetime(getter("DATE-OBS"))
    frame_type = _frame_type(getter("IMAGETYP") or getter("FRAME"))
    x_binning = getter("XBINNING")
    y_binning = getter("YBINNING")
    binning = (
        f"{x_binning}x{y_binning}"
        if x_binning is not None and y_binning is not None
        else None
    )
    capture_metadata: dict[str, JsonValue] = {
        "cameraModel": _string_or_none(getter("INSTRUME")),
        "bayerPattern": _bayer(getter("BAYERPAT")),
        "colorFormat": _string_or_none(getter("COLORTYP")),
        "exposureSeconds": _number_or_none(getter("EXPTIME")),
        "gain": _number_or_none(getter("GAIN")),
        "temperatureCelsius": _number_or_none(
            getter("CCD-TEMP") if getter("CCD-TEMP") is not None else getter("TEMP"),
        ),
        "binning": binning,
        "capturedAt": observed_at.isoformat().replace("+00:00", "Z")
        if observed_at
        else None,
        "captureSoftware": _string_or_none(getter("SWCREATE")),
    }
    bitpix = getter("BITPIX")
    if isinstance(bitpix, int) and bitpix in {-64, -32, 8, 16, 32, 64}:
        capture_metadata["fitsBitpix"] = bitpix
    return {
        "target_name": _string_or_none(getter("OBJECT")),
        "observed_at": observed_at,
        "frame_type": frame_type,
        "capture_metadata": capture_metadata,
    }


def _astropy_datetime(value: object) -> datetime | None:
    if value is None:
        return None
    try:
        from astropy.time import Time

        parsed = Time(value).to_datetime(timezone=timezone.utc)
    except (ImportError, TypeError, ValueError):
        return None
    return parsed if isinstance(parsed, datetime) else None


def _frame_type(value: object) -> FrameType | None:
    if not isinstance(value, str):
        return None
    normalized = value.upper().replace("-", "_").replace(" ", "_")
    aliases = {
        "BIAS": FrameType.OFFSET,
        "OFFSET": FrameType.OFFSET,
        "DARK": FrameType.DARK,
        "DARKFLAT": FrameType.DARK_FLAT,
        "DARK_FLAT": FrameType.DARK_FLAT,
        "FLAT": FrameType.FLAT,
        "LIGHT": FrameType.LIGHT,
        "OBJECT": FrameType.LIGHT,
        "VIDEO": FrameType.VIDEO,
    }
    return aliases.get(normalized)


def _bayer(value: object) -> str | None:
    if not isinstance(value, str):
        return None
    normalized = value.upper()
    return normalized if normalized in {"RGGB", "GRBG", "GBRG", "BGGR"} else None


def _string_or_none(value: object) -> str | None:
    return str(value).strip() if value is not None and str(value).strip() else None


def _number_or_none(value: object) -> int | float | None:
    if isinstance(value, bool):
        return None
    if isinstance(value, (int, float)):
        return value
    try:
        return float(value) if value is not None else None
    except (TypeError, ValueError):
        return None
