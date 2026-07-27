#!/usr/bin/env python3
from __future__ import annotations

import argparse
import ast
import re
import tomllib
from pathlib import Path


VERSION_PATTERN = re.compile(r"\d+\.\d+\.\d+")
TAG_URL_PATTERN = re.compile(
    r"(?:archive/refs/tags|releases/download)/v(\d+\.\d+\.\d+)"
)


def parse_arguments() -> argparse.Namespace:
    parser = argparse.ArgumentParser()
    parser.add_argument("--version", required=True)
    parser.add_argument("--python-directory", required=True, type=Path)
    return parser.parse_args()


def read_module_version(path: Path) -> str:
    module = ast.parse(path.read_text(encoding="utf-8"), filename=str(path))
    for statement in module.body:
        if (
            isinstance(statement, ast.Assign)
            and any(
                isinstance(target, ast.Name) and target.id == "__version__"
                for target in statement.targets
            )
            and isinstance(statement.value, ast.Constant)
            and isinstance(statement.value.value, str)
        ):
            return statement.value.value
    raise ValueError(f"{path} does not define a static __version__ string.")


def main() -> int:
    arguments = parse_arguments()
    if not VERSION_PATTERN.fullmatch(arguments.version):
        raise ValueError("Version must be a three-part numeric version.")
    python_directory = arguments.python_directory.resolve()
    pyproject_path = python_directory / "pyproject.toml"
    version_path = python_directory / "src/astronomy_cloud/_version.py"
    pyproject = tomllib.loads(pyproject_path.read_text(encoding="utf-8"))
    declared_versions = {
        "pyproject.toml": pyproject.get("project", {}).get("version"),
        "_version.py": read_module_version(version_path),
    }
    mismatches = {
        source: value
        for source, value in declared_versions.items()
        if value != arguments.version
    }
    if mismatches:
        details = ", ".join(
            f"{source}={value!r}"
            for source, value in sorted(mismatches.items())
        )
        raise ValueError(f"Connector version drift: {details}.")

    frozen_tags: dict[Path, set[str]] = {}
    assets_directory = python_directory / "src/astronomy_cloud/assets"
    for path in assets_directory.rglob("*"):
        if not path.is_file():
            continue
        try:
            content = path.read_text(encoding="utf-8")
        except UnicodeDecodeError:
            continue
        versions = set(TAG_URL_PATTERN.findall(content))
        if versions:
            frozen_tags[path] = versions
    invalid_assets = {
        path: versions
        for path, versions in frozen_tags.items()
        if versions != {arguments.version}
    }
    if invalid_assets:
        details = ", ".join(
            f"{path.relative_to(python_directory)}={sorted(versions)}"
            for path, versions in sorted(
                invalid_assets.items(),
                key=lambda item: str(item[0]),
            )
        )
        raise ValueError(f"Frozen connector asset version drift: {details}.")

    print(
        f"Release version {arguments.version} matches Python metadata, "
        f"runtime metadata and {len(frozen_tags)} frozen asset file(s)."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
