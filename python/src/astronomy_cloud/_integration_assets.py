from __future__ import annotations

import json
import os
import shlex
import stat
import subprocess
import sys
import tempfile
from importlib import resources
from pathlib import Path
from typing import Literal


SETUP_EXECUTABLE_PLACEHOLDER = "__ASTRONOMY_CLOUD_SETUP_EXECUTABLE__"
AssetSyntax = Literal["raw", "shell", "python", "javascript"]


def path_uses_link(path: Path) -> bool:
    candidate = path.expanduser()
    if candidate.drive and not candidate.is_absolute():
        return True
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
            if stat.S_ISLNK(metadata.st_mode):
                return True
            file_attributes = getattr(metadata, "st_file_attributes", 0)
            reparse_point = getattr(
                stat,
                "FILE_ATTRIBUTE_REPARSE_POINT",
                0x400,
            )
            if file_attributes & reparse_point:
                return True
        except FileNotFoundError:
            pass
        except OSError:
            return True
    return False


def rendered_asset_bytes(
    segments: tuple[str, ...],
    *,
    setup_executable: str | os.PathLike[str] | None = None,
    syntax: AssetSyntax = "raw",
) -> bytes:
    data = _asset_bytes(segments)
    if syntax == "raw":
        return data

    executable = os.fspath(setup_executable or "astronomy-cloud-setup")
    if syntax == "shell":
        replacement = (
            subprocess.list2cmdline([executable])
            if os.name == "nt"
            else shlex.quote(executable)
        )
    elif syntax == "python":
        replacement = repr(executable)
    else:
        replacement = json.dumps(executable)
    if syntax == "python":
        placeholder_text = repr(SETUP_EXECUTABLE_PLACEHOLDER)
    elif syntax == "javascript":
        placeholder_text = json.dumps(SETUP_EXECUTABLE_PLACEHOLDER)
    else:
        placeholder_text = SETUP_EXECUTABLE_PLACEHOLDER
    placeholder = placeholder_text.encode("utf-8")
    if placeholder not in data:
        raise RuntimeError("The packaged integration asset is missing its launcher.")
    return data.replace(placeholder, replacement.encode("utf-8"))


def install_asset(
    target: Path,
    segments: tuple[str, ...],
    *,
    setup_executable: str | os.PathLike[str] | None = None,
    syntax: AssetSyntax = "raw",
    mode: int = 0o600,
) -> Path:
    if path_uses_link(target):
        raise RuntimeError("Refusing to use a linked integration path.")
    if target.exists() and not target.is_file():
        raise RuntimeError("An integration target is not a regular file.")

    target.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
    if path_uses_link(target):
        raise RuntimeError("Refusing to use a linked integration path.")
    data = rendered_asset_bytes(
        segments,
        setup_executable=setup_executable,
        syntax=syntax,
    )
    temporary_name: str | None = None
    try:
        with tempfile.NamedTemporaryFile(
            dir=target.parent,
            prefix=".astronomy-cloud-",
            delete=False,
        ) as temporary:
            temporary.write(data)
            temporary.flush()
            os.fsync(temporary.fileno())
            temporary_name = temporary.name
        os.chmod(temporary_name, mode)
        if path_uses_link(target):
            raise RuntimeError("Refusing to use a linked integration path.")
        os.replace(temporary_name, target)
        temporary_name = None
    finally:
        if temporary_name is not None:
            try:
                os.unlink(temporary_name)
            except FileNotFoundError:
                pass
    return target


def _asset_bytes(segments: tuple[str, ...]) -> bytes:
    frozen_root = getattr(sys, "_MEIPASS", None)
    if isinstance(frozen_root, str) and segments and segments[0] == "assets":
        frozen_asset = Path(frozen_root).joinpath(*segments)
        if frozen_asset.is_file():
            return frozen_asset.read_bytes()

    resource = resources.files("astronomy_cloud")
    for segment in segments:
        resource = resource.joinpath(segment)
    return resource.read_bytes()
