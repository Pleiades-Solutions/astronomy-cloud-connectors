from __future__ import annotations

import subprocess
import sys
from pathlib import Path

import sirilpy as s


_SETUP_EXECUTABLE = '__ASTRONOMY_CLOUD_SETUP_EXECUTABLE__'


if not s.check_module_version(">=1.0.0"):
    print("Astronomy Cloud requires Siril 1.4 or newer.")
    raise SystemExit(1)


def _require_file(value: str | None, working_directory: Path) -> Path:
    if not value:
        raise RuntimeError("The Siril sequence contains an unsaved frame.")
    path = Path(value).expanduser()
    if not path.is_absolute():
        path = working_directory / path
    if not path.is_file():
        raise RuntimeError("The Siril sequence contains an unsaved frame.")
    return path


def _sequence_files(
    interface: s.SirilInterface,
    sequence: object,
    working_directory: Path,
) -> tuple[Path, ...]:
    sequence_type = sequence.type
    if sequence_type == s.SequenceType.SEQ_INTERNAL:
        raise RuntimeError("The active Siril sequence has not been saved.")
    if sequence_type == s.SequenceType.SEQ_REGULAR:
        return tuple(
            _require_file(
                interface.get_seq_frame_filename(index),
                working_directory,
            )
            for index in range(int(sequence.number))
        )

    suffixes: tuple[str, ...]
    if sequence_type == s.SequenceType.SEQ_SER:
        suffixes = (".ser",)
    elif sequence_type == s.SequenceType.SEQ_AVI:
        suffixes = (".avi", ".mp4", ".mov", ".mkv", ".webm", ".mpg", ".mpeg")
    elif sequence_type == s.SequenceType.SEQ_FITSEQ:
        suffixes = (".fit", ".fits", ".fts", ".fit.fz", ".fits.fz")
    else:
        raise RuntimeError("The active Siril sequence type is not supported.")

    root = Path(str(sequence.seqname)).expanduser()
    candidates = [root if root.is_absolute() else working_directory / root]
    for base in tuple(candidates):
        if base.suffix.lower() not in suffixes:
            candidates.extend(Path(f"{base}{suffix}") for suffix in suffixes)
    for candidate in candidates:
        if candidate.is_file():
            return (candidate,)
    raise RuntimeError("The active Siril sequence is not backed by a saved file.")


def _upload(path: Path) -> None:
    result = subprocess.run(
        [
            _SETUP_EXECUTABLE,
            "--run-integration",
            "siril",
            str(path),
        ],
        check=False,
        capture_output=True,
        text=True,
    )
    if result.returncode != 0:
        detail = result.stderr.strip()
        raise RuntimeError(detail or "The Astronomy Cloud upload failed.")


def main() -> int:
    interface = s.SirilInterface()
    interface.connect()
    try:
        if not interface.is_sequence_loaded():
            raise RuntimeError("No sequence is loaded in Siril.")
        sequence = interface.get_seq()
        if sequence is None:
            raise RuntimeError("Siril did not return sequence metadata.")
        working_directory = Path(interface.get_siril_wd()).expanduser()
        paths = _sequence_files(interface, sequence, working_directory)
        for path in dict.fromkeys(paths):
            _upload(path)
        interface.log(
            f"Astronomy Cloud: {len(paths)} sequence file(s) uploaded.",
            s.LogColor.GREEN,
        )
        return 0
    except Exception as error:
        interface.log(f"Astronomy Cloud: {error}", s.LogColor.RED)
        return 1
    finally:
        interface.disconnect()


if __name__ == "__main__":
    sys.exit(main())
