from __future__ import annotations

import argparse
import hashlib
import os
import shlex
import subprocess
from pathlib import Path

from IPython.core.magic import Magics, line_cell_magic, line_magic, magics_class


_SETUP_EXECUTABLE = '__ASTRONOMY_CLOUD_SETUP_EXECUTABLE__'
_CONNECTION_TYPE = "JUPYTER_EXTENSION"


def _run_helper(arguments: list[str]) -> subprocess.CompletedProcess[str]:
    completed = subprocess.run(
        [_SETUP_EXECUTABLE, *arguments],
        check=False,
        capture_output=True,
        text=True,
    )
    if completed.returncode not in (0, 75):
        detail = completed.stderr.strip() or completed.stdout.strip()
        raise RuntimeError(detail or "Astronomy Cloud could not complete the upload.")
    return completed


def _spool_path() -> Path:
    completed = _run_helper(["--jupyter-spool", "--suffix", ".fits"])
    lines = [line.strip() for line in completed.stdout.splitlines() if line.strip()]
    if not lines:
        raise RuntimeError("Astronomy Cloud could not prepare a durable file.")
    return Path(lines[-1])


def _fits_name(value: str | None) -> str:
    name = Path(value or "astronomy-cloud.fits").name
    if not name.lower().endswith((".fit", ".fits", ".fts")):
        name = f"{name}.fits"
    return name


def _materialize(value: object, name: str | None) -> tuple[Path, bool, str]:
    if isinstance(value, (str, os.PathLike)):
        path = Path(value).expanduser()
        if not path.is_file():
            raise FileNotFoundError("The selected notebook file does not exist.")
        return path, False, Path(name).name if name else path.name

    path = _spool_path()
    display_name = _fits_name(name)
    try:
        if hasattr(value, "writeto"):
            try:
                value.writeto(path, overwrite=True, output_verify="exception")
            except TypeError:
                value.writeto(path, overwrite=True)
        elif hasattr(value, "write"):
            value.write(path, format="fits", overwrite=True)
        else:
            from astropy.io import fits

            fits.PrimaryHDU(value).writeto(
                path,
                overwrite=True,
                output_verify="exception",
            )
    except Exception:
        path.unlink(missing_ok=True)
        raise
    return path, True, display_name


def _source_key(label: str) -> str:
    identity = f"{Path.cwd()}::{label}"
    digest = hashlib.sha256(os.fsencode(identity)).hexdigest()
    return f"jupyter:{digest}"


def _upload_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(prog="%astronomy_cloud_upload")
    parser.add_argument("value", nargs="?", default="")
    parser.add_argument("--name")
    parser.add_argument("--source-key")
    parser.add_argument("--target-name")
    parser.add_argument("--project-kind")
    parser.add_argument("--observed-at")
    parser.add_argument("--frame-type")
    parser.add_argument("--project-id")
    parser.add_argument("--session-id")
    return parser


@magics_class
class AstronomyCloudMagics(Magics):
    @line_cell_magic
    def astronomy_cloud_upload(
        self,
        line: str,
        cell: str | None = None,
    ) -> object:
        arguments = _upload_parser().parse_args(shlex.split(line))
        if cell is not None:
            value = self.shell.ev(cell)
            label = arguments.name or "cell"
        elif arguments.value in self.shell.user_ns:
            value = self.shell.user_ns[arguments.value]
            label = arguments.value
        else:
            value = arguments.value
            label = arguments.value

        path, ephemeral, display_name = _materialize(value, arguments.name)
        command = [
            "--run-integration",
            "jupyter",
            os.fspath(path),
            "--name",
            display_name,
        ]
        source_key = arguments.source_key or (
            _source_key(label or display_name) if ephemeral else None
        )
        for option, option_value in (
            ("--source-key", source_key),
            ("--target-name", arguments.target_name),
            ("--project-kind", arguments.project_kind),
            ("--observed-at", arguments.observed_at),
            ("--frame-type", arguments.frame_type),
            ("--project-id", arguments.project_id),
            ("--session-id", arguments.session_id),
        ):
            if option_value:
                command.extend((option, option_value))
        if ephemeral:
            command.append("--ephemeral")

        completed = _run_helper(command)
        output = completed.stdout.strip()
        if output:
            print(output)
        if completed.returncode == 75:
            print("Astronomy Cloud kept this transfer safely queued for retry.")
        return completed.returncode

    @line_magic
    def astronomy_cloud_status(self, _line: str) -> None:
        completed = _run_helper(
            [
                "--connector-cli",
                "--connection-type",
                _CONNECTION_TYPE,
                "--credential-key",
                "jupyter",
                "status",
            ]
        )
        print(completed.stdout.strip())

    @line_magic
    def astronomy_cloud_resume(self, _line: str) -> None:
        completed = _run_helper(
            [
                "--connector-cli",
                "--connection-type",
                _CONNECTION_TYPE,
                "--credential-key",
                "jupyter",
                "resume",
                "--include-failed",
            ]
        )
        print(completed.stdout.strip())


shell = get_ipython()
if shell is not None:
    shell.register_magics(AstronomyCloudMagics)
