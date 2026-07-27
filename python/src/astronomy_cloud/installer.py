from __future__ import annotations

import argparse
import json
import os
import shutil
import sys
from dataclasses import dataclass, replace
from pathlib import Path
from typing import Sequence

from ._integration_assets import (
    AssetSyntax,
    install_asset,
    path_uses_link,
    rendered_asset_bytes,
)


INTEGRATION_NAMES = ("ds9", "siril", "pixinsight", "jupyter")
_LABELS = {
    "ds9": "SAOImage DS9",
    "siril": "Siril",
    "pixinsight": "PixInsight",
    "jupyter": "Jupyter",
}


@dataclass(frozen=True)
class ResourceTarget:
    resource: tuple[str, ...]
    path: Path
    syntax: AssetSyntax = "raw"


@dataclass(frozen=True)
class IntegrationPlan:
    integration: str
    detected: bool
    destination: Path | None
    targets: tuple[ResourceTarget, ...] = ()
    issue: str | None = None
    issue_code: str | None = None
    action: str = "skip"
    status: str = "not-detected"
    message: str = ""

    def as_dict(self) -> dict[str, object]:
        return {
            "integration": self.integration,
            "detected": self.detected,
            "destination": str(self.destination) if self.destination else None,
            "action": self.action,
            "status": self.status,
            "message": self.message,
            "issueCode": self.issue_code,
        }


def detect_integrations(
    selected: Sequence[str] | None = None,
) -> tuple[IntegrationPlan, ...]:
    requested = set(selected or INTEGRATION_NAMES)
    detectors = {
        "ds9": _detect_ds9,
        "siril": _detect_siril,
        "pixinsight": _detect_pixinsight,
        "jupyter": _detect_jupyter,
    }
    return tuple(
        _finish_plan(detectors[name]())
        for name in INTEGRATION_NAMES
        if name in requested
    )


def _detect_ds9() -> IntegrationPlan:
    destination = Path.home() / "bin" / "astronomy-cloud.ds9"
    executable = _find_application(
        ("ds9", "SAOImageDS9"),
        _platform_candidates(
            windows=(
                _program_files("SAOImageDS9", "ds9.exe"),
                _program_files("SAOImage DS9", "ds9.exe"),
                _local_app_data("Programs", "SAOImageDS9", "ds9.exe"),
                Path("C:/SAOImageDS9/ds9.exe"),
            ),
            macos=(
                Path("/Applications/SAOImageDS9.app/Contents/MacOS/ds9"),
                Path("/Applications/SAOImageDS9.app"),
                Path("/Applications/DS9.app/Contents/MacOS/ds9"),
                Path.home()
                / "Applications"
                / "SAOImageDS9.app"
                / "Contents"
                / "MacOS"
                / "ds9",
            ),
            linux=(
                Path("/usr/bin/ds9"),
                Path("/usr/local/bin/ds9"),
                Path("/opt/SAOImageDS9/ds9"),
            ),
        ),
        windows_names=("ds9.exe",),
    )
    target = ResourceTarget(
        ("assets", "ds9", "astronomy-cloud.ds9"),
        destination,
        "shell",
    )
    detected = executable is not None or destination.is_file()
    return IntegrationPlan(
        integration="ds9",
        detected=detected,
        destination=destination,
        targets=(target,) if detected else (),
        message=(
            "DS9 was found."
            if detected
            else "DS9 was not found; nothing will be changed."
        ),
    )


def _detect_siril() -> IntegrationPlan:
    if os.name == "nt":
        base = _environment_path("APPDATA") or Path.home() / "AppData" / "Roaming"
        destination = base / "siril" / "scripts"
    else:
        destination = Path.home() / ".siril" / "scripts"

    executable = _find_application(
        ("siril", "siril-cli"),
        _platform_candidates(
            windows=(
                _program_files("Siril", "bin", "siril.exe"),
                _program_files("Siril", "siril.exe"),
                _local_app_data("Programs", "Siril", "bin", "siril.exe"),
            ),
            macos=(
                Path("/Applications/Siril.app/Contents/MacOS/siril"),
                Path.home()
                / "Applications"
                / "Siril.app"
                / "Contents"
                / "MacOS"
                / "siril",
            ),
            linux=(
                Path("/usr/bin/siril"),
                Path("/usr/local/bin/siril"),
                Path("/var/lib/flatpak/app/org.siril.Siril"),
                Path.home() / ".local/share/flatpak/app/org.siril.Siril",
            ),
        ),
        windows_names=("siril.exe",),
    )
    targets = tuple(
        ResourceTarget(
            ("assets", "siril", name),
            destination / name,
            "python",
        )
        for name in ("AstronomyCloudUpload.py", "AstronomyCloudUploadSequence.py")
    )
    detected = executable is not None or any(
        target.path.is_file() for target in targets
    )
    return IntegrationPlan(
        integration="siril",
        detected=detected,
        destination=destination,
        targets=targets if detected else (),
        message=(
            "Siril was found."
            if detected
            else "Siril was not found; nothing will be changed."
        ),
    )


def _detect_pixinsight() -> IntegrationPlan:
    executable = _find_application(
        ("PixInsight", "pixinsight"),
        _platform_candidates(
            windows=(
                _program_files("PixInsight", "bin", "PixInsight.exe"),
                _program_files("PixInsight", "PixInsight.exe"),
                _local_app_data("Programs", "PixInsight", "bin", "PixInsight.exe"),
            ),
            macos=(
                Path(
                    "/Applications/PixInsight/PixInsight.app/Contents/MacOS/PixInsight"
                ),
                Path("/Applications/PixInsight/PixInsight.app"),
                Path("/Applications/PixInsight.app/Contents/MacOS/PixInsight"),
                Path("/Applications/PixInsight.app"),
                Path.home()
                / "Applications"
                / "PixInsight.app"
                / "Contents"
                / "MacOS"
                / "PixInsight",
            ),
            linux=(
                Path("/opt/PixInsight/bin/PixInsight"),
                Path("/usr/local/PixInsight/bin/PixInsight"),
            ),
        ),
        windows_names=("PixInsight.exe",),
    )
    scripts = _pixinsight_scripts_directory(executable)
    if scripts is None:
        return IntegrationPlan(
            integration="pixinsight",
            detected=executable is not None,
            destination=None,
            issue_code="PIXINSIGHT_SCRIPTS_DIRECTORY_UNKNOWN",
            issue=(
                "PixInsight was found, but its scripts directory could not be "
                "identified safely."
                if executable is not None
                else None
            ),
            message=(
                "PixInsight was found, but its scripts directory needs to be "
                "selected from PixInsight."
                if executable is not None
                else "PixInsight was not found; nothing will be changed."
            ),
        )

    destination = scripts / "AstronomyCloud"
    target = ResourceTarget(
        ("assets", "pixinsight", "AstronomyCloudUpload.js"),
        destination / "AstronomyCloudUpload.js",
        "javascript",
    )
    if not _can_write_in(scripts) or (
        target.path.exists() and not os.access(target.path, os.W_OK)
    ):
        issue = (
            "PixInsight's scripts directory is not writable. Re-run the signed "
            "installer with administrator permission, or add Astronomy Cloud "
            "from Script > Feature Scripts in PixInsight."
        )
        return IntegrationPlan(
            integration="pixinsight",
            detected=True,
            destination=destination,
            issue_code="PIXINSIGHT_SCRIPTS_DIRECTORY_NOT_WRITABLE",
            issue=issue,
            message=issue,
        )
    return IntegrationPlan(
        integration="pixinsight",
        detected=True,
        destination=destination,
        targets=(target,),
        message="PixInsight was found.",
    )


def _detect_jupyter() -> IntegrationPlan:
    executable = _find_application(
        ("jupyter-lab", "jupyter-notebook", "jupyter-server"),
        _platform_candidates(
            windows=(
                Path.home() / "anaconda3" / "Scripts" / "jupyter-lab.exe",
                Path.home() / "miniconda3" / "Scripts" / "jupyter-lab.exe",
                _local_app_data(
                    "Programs",
                    "Jupyter",
                    "jupyter-lab.exe",
                ),
                _local_app_data(
                    "Programs",
                    "JupyterLab",
                    "JupyterLab.exe",
                ),
            ),
            macos=(
                Path.home() / "anaconda3" / "bin" / "jupyter-lab",
                Path.home() / "miniconda3" / "bin" / "jupyter-lab",
                Path("/opt/anaconda3/bin/jupyter-lab"),
                Path("/opt/homebrew/bin/jupyter-lab"),
                Path("/Applications/Anaconda-Navigator.app"),
                Path("/Applications/JupyterLab.app"),
            ),
            linux=(
                Path.home() / "anaconda3" / "bin" / "jupyter-lab",
                Path.home() / "miniconda3" / "bin" / "jupyter-lab",
                Path("/opt/anaconda3/bin/jupyter-lab"),
                Path("/usr/bin/jupyter-lab"),
                Path("/usr/local/bin/jupyter-lab"),
            ),
        ),
    )
    destination = _ipython_startup_directory()
    target = ResourceTarget(
        (
            "assets",
            "jupyter",
            "ipython",
            "profile_default",
            "startup",
            "50-astronomy-cloud.py",
        ),
        destination / "50-astronomy-cloud.py",
        "python",
    )
    detected = executable is not None or target.path.is_file()
    return IntegrationPlan(
        integration="jupyter",
        detected=detected,
        destination=destination,
        targets=(target,) if detected else (),
        message=(
            "Jupyter was found."
            if detected
            else "Jupyter was not found; nothing will be changed."
        ),
    )


def _finish_plan(plan: IntegrationPlan) -> IntegrationPlan:
    if not plan.detected:
        return replace(plan, action="skip", status="not-detected")
    if plan.issue:
        return replace(plan, action="skip", status="unavailable")

    unsafe = _unsafe_target(plan.targets)
    if unsafe:
        return replace(
            plan,
            issue=unsafe,
            action="skip",
            status="unavailable",
            message=unsafe,
        )

    matches = tuple(_target_matches(target) for target in plan.targets)
    if matches and all(matches):
        return replace(
            plan,
            action="none",
            status="already-installed",
            message=_ready_message(plan.integration, already_installed=True),
        )
    action = (
        "update" if any(target.path.exists() for target in plan.targets) else "install"
    )
    return replace(plan, action=action, status="planned")


def install_integrations(
    plans: Sequence[IntegrationPlan],
) -> tuple[IntegrationPlan, ...]:
    results: list[IntegrationPlan] = []
    for plan in plans:
        if plan.action not in {"install", "update"}:
            results.append(plan)
            continue
        try:
            _install(plan)
            if not all(_target_matches(target) for target in plan.targets):
                raise RuntimeError("Installed files did not match the packaged assets.")
        except (OSError, RuntimeError) as error:
            results.append(
                replace(
                    plan,
                    status="failed",
                    message=f"{_LABELS[plan.integration]}: {error}",
                )
            )
        else:
            results.append(
                replace(
                    plan,
                    status="installed" if plan.action == "install" else "updated",
                    message=_ready_message(plan.integration),
                )
            )
    return tuple(results)


def _install(plan: IntegrationPlan) -> None:
    unsafe = _unsafe_target(plan.targets)
    if unsafe:
        raise RuntimeError(unsafe)
    if plan.destination is None:
        raise RuntimeError("No safe installation destination was found.")

    if plan.integration == "ds9":
        from .integrations.ds9 import install_analysis_menu

        install_analysis_menu(
            plan.destination,
            setup_executable=_setup_executable(),
        )
    elif plan.integration == "siril":
        from .integrations.siril import install_scripts

        install_scripts(
            plan.destination,
            setup_executable=_setup_executable(),
        )
    elif plan.integration == "pixinsight":
        from .integrations.pixinsight import install_script

        install_script(
            plan.destination,
            setup_executable=_setup_executable(),
        )
    elif plan.integration == "jupyter":
        target = plan.targets[0]
        install_asset(
            target.path,
            target.resource,
            setup_executable=_setup_executable(),
            syntax=target.syntax,
        )
    else:
        raise RuntimeError("Unknown integration.")


def _target_matches(target: ResourceTarget) -> bool:
    try:
        expected = rendered_asset_bytes(
            target.resource,
            setup_executable=_setup_executable(),
            syntax=target.syntax,
        )
        return target.path.is_file() and target.path.read_bytes() == expected
    except OSError:
        return False


def _unsafe_target(targets: Sequence[ResourceTarget]) -> str | None:
    for target in targets:
        if path_uses_link(target.path):
            return (
                f"Refusing to use the linked path configured for "
                f"{_LABELS.get(target.path.stem.lower(), 'this integration')}."
            )
        if target.path.exists() and not target.path.is_file():
            return "An installation target exists but is not a regular file."
    return None


def _find_application(
    command_names: Sequence[str],
    candidates: Sequence[Path | None],
    *,
    windows_names: Sequence[str] = (),
) -> Path | None:
    paths: list[Path | None] = [
        Path(found) if (found := shutil.which(command)) else None
        for command in command_names
    ]
    if os.name == "nt":
        paths.extend(_windows_app_paths(windows_names))
    paths.extend(candidates)
    for path in _unique_paths(paths):
        if path.is_file() or path.is_dir():
            return path
    return None


def _pixinsight_scripts_directory(executable: Path | None) -> Path | None:
    candidates: list[Path | None] = []
    if executable is not None:
        bundle = (
            executable
            if executable.suffix == ".app"
            else next(
                (parent for parent in executable.parents if parent.suffix == ".app"),
                None,
            )
        )
        if bundle is not None:
            candidates.extend(
                (
                    bundle / "Contents" / "Resources" / "src" / "scripts",
                    bundle / "Contents" / "MacOS" / "src" / "scripts",
                    bundle / "Contents" / "src" / "scripts",
                )
            )
        candidates.extend(
            (
                executable.parent / "src" / "scripts",
                executable.parent.parent / "src" / "scripts",
                executable.parent / "scripts",
                executable.parent.parent / "scripts",
            )
        )
    candidates.extend(
        _platform_candidates(
            windows=(
                _program_files("PixInsight", "src", "scripts"),
                _local_app_data("Programs", "PixInsight", "src", "scripts"),
            ),
            macos=(
                Path(
                    "/Applications/PixInsight/PixInsight.app/Contents/Resources/src/scripts"
                ),
                Path(
                    "/Applications/PixInsight/PixInsight.app/Contents/MacOS/src/scripts"
                ),
                Path("/Applications/PixInsight.app/Contents/Resources/src/scripts"),
            ),
            linux=(
                Path("/opt/PixInsight/src/scripts"),
                Path("/usr/local/PixInsight/src/scripts"),
            ),
        )
    )
    for candidate in _unique_paths(candidates):
        if candidate.is_dir():
            return candidate
    return None


def _ipython_startup_directory() -> Path:
    configured = (
        _environment_path("IPYTHONDIR")
        or _environment_path("IPYTHON_DIR")
    )
    default = Path.home() / ".ipython"
    legacy = Path.home() / ".config" / "ipython"
    root = configured or (
        legacy
        if legacy.is_dir() and not default.exists()
        else default
    )
    return root / "profile_default" / "startup"


def _platform_candidates(
    *,
    windows: Sequence[Path | None],
    macos: Sequence[Path | None],
    linux: Sequence[Path | None],
) -> tuple[Path | None, ...]:
    if os.name == "nt":
        return tuple(windows)
    if sys.platform == "darwin":
        return tuple(macos)
    return tuple(linux)


def _program_files(*segments: str) -> Path | None:
    base = _environment_path("ProgramFiles")
    return base.joinpath(*segments) if base else None


def _local_app_data(*segments: str) -> Path | None:
    base = _environment_path("LOCALAPPDATA")
    return base.joinpath(*segments) if base else None


def _environment_path(name: str) -> Path | None:
    value = os.environ.get(name)
    return Path(value).expanduser() if value else None


def _unique_paths(paths: Sequence[Path | None]) -> tuple[Path, ...]:
    unique: list[Path] = []
    seen: set[str] = set()
    for path in paths:
        if path is None:
            continue
        key = os.path.normcase(os.path.abspath(os.fspath(path)))
        if key not in seen:
            seen.add(key)
            unique.append(path)
    return tuple(unique)


def _can_write_in(directory: Path) -> bool:
    candidate = directory
    while not candidate.exists() and candidate != candidate.parent:
        candidate = candidate.parent
    return candidate.is_dir() and os.access(candidate, os.W_OK | os.X_OK)


def _windows_app_paths(names: Sequence[str]) -> tuple[Path, ...]:
    if os.name != "nt":
        return ()
    try:
        import winreg
    except ImportError:
        return ()

    paths: list[Path] = []
    access_modes = (
        getattr(winreg, "KEY_WOW64_64KEY", 0),
        getattr(winreg, "KEY_WOW64_32KEY", 0),
    )
    for hive in (winreg.HKEY_CURRENT_USER, winreg.HKEY_LOCAL_MACHINE):
        for name in names:
            key_name = (
                f"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\App Paths\\{name}"
            )
            for view in access_modes:
                try:
                    with winreg.OpenKey(
                        hive,
                        key_name,
                        0,
                        winreg.KEY_READ | view,
                    ) as key:
                        value, _ = winreg.QueryValueEx(key, "")
                except OSError:
                    continue
                if isinstance(value, str) and value.strip():
                    paths.append(Path(os.path.expandvars(value.strip().strip('"'))))
    return tuple(paths)


def _parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="astronomy-cloud-setup",
        description=(
            "Detect installed astronomy applications and add their Astronomy "
            "Cloud commands in the right locations."
        ),
    )
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument(
        "--dry-run",
        action="store_true",
        help="Show what would be installed without changing any file.",
    )
    mode.add_argument(
        "--yes",
        action="store_true",
        help="Install everything detected without asking for confirmation.",
    )
    parser.add_argument(
        "--only",
        nargs="+",
        choices=INTEGRATION_NAMES,
        metavar="INTEGRATION",
        help="Limit setup to one or more detected integrations.",
    )
    parser.add_argument(
        "--json",
        action="store_true",
        help=(
            "Print one machine-readable result. Without --yes, JSON mode is "
            "always a preview."
        ),
    )
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    raw_arguments = list(argv if argv is not None else sys.argv[1:])
    delegated = _run_embedded_command(raw_arguments)
    if delegated is not None:
        return delegated

    arguments = _parser().parse_args(raw_arguments)
    plans = detect_integrations(arguments.only)
    preview_only = arguments.dry_run or (arguments.json and not arguments.yes)
    cancelled = False

    if not arguments.json:
        _print_preview(plans)

    actionable = any(plan.action in {"install", "update"} for plan in plans)
    should_install = arguments.yes and not arguments.dry_run
    if actionable and not preview_only and not should_install:
        if sys.stdin.isatty():
            should_install = _confirm()
            cancelled = not should_install
        else:
            preview_only = True
            if not arguments.json:
                print("\nPreview only. Run again with --yes to install.")

    results = (
        install_integrations(plans)
        if actionable and should_install
        else _preview_results(plans, cancelled=cancelled)
    )
    failed = any(result.status == "failed" for result in results)

    if arguments.json:
        print(
            json.dumps(
                {
                    "platform": _platform_name(),
                    "dryRun": not should_install,
                    "cancelled": cancelled,
                    "success": not failed,
                    "results": [result.as_dict() for result in results],
                },
                separators=(",", ":"),
            )
        )
    else:
        _print_result(results, installed=should_install, cancelled=cancelled)
    return 1 if failed else 0


def _preview_results(
    plans: Sequence[IntegrationPlan],
    *,
    cancelled: bool,
) -> tuple[IntegrationPlan, ...]:
    return tuple(
        replace(
            plan,
            status="cancelled" if cancelled else "planned",
            message=(
                "Installation was cancelled."
                if cancelled
                else f"{_LABELS[plan.integration]} is ready to install."
            ),
        )
        if plan.action in {"install", "update"}
        else plan
        for plan in plans
    )


def _print_preview(plans: Sequence[IntegrationPlan]) -> None:
    print("Astronomy Cloud setup")
    print("The following applications were checked without opening them:\n")
    for plan in plans:
        label = _LABELS[plan.integration]
        if plan.status == "not-detected":
            print(f"  - {label}: not found")
        elif plan.status == "unavailable":
            print(f"  ! {label}: {plan.message}")
        elif plan.status == "already-installed":
            print(f"  ✓ {label}: already installed")
        else:
            verb = "update" if plan.action == "update" else "install"
            print(f"  + {label}: {verb} in {plan.destination}")


def _confirm() -> bool:
    try:
        answer = input("\nInstall the detected integrations now? [Y/n] ").strip()
    except EOFError:
        return False
    return answer.lower() in {"", "y", "yes", "o", "oui"}


def _print_result(
    results: Sequence[IntegrationPlan],
    *,
    installed: bool,
    cancelled: bool,
) -> None:
    if cancelled:
        print("\nNothing was changed.")
        return
    failed = [result for result in results if result.status == "failed"]
    changed = [
        result for result in results if result.status in {"installed", "updated"}
    ]
    if failed:
        print("\nSome integrations could not be installed:", file=sys.stderr)
        for result in failed:
            print(f"  - {result.message}", file=sys.stderr)
    elif changed:
        print(f"\nReady. {len(changed)} integration(s) installed.")
        print("Restart the astronomy applications to see Astronomy Cloud.")
        if any(
            result.integration in {"ds9", "siril", "pixinsight"} for result in changed
        ):
            print(
                "Your browser will open on the first upload to connect Astronomy Cloud."
            )
    elif installed:
        print("\nEverything detected was already installed.")
    else:
        print("\nPreview complete. Nothing was changed.")


def _platform_name() -> str:
    if os.name == "nt":
        return "windows"
    if sys.platform == "darwin":
        return "macos"
    return "linux"


def _run_embedded_command(arguments: Sequence[str]) -> int | None:
    if arguments[:1] == ["--check-keyring"]:
        import keyring

        backend = keyring.get_keyring()
        try:
            available = float(backend.priority) > 0
        except (RuntimeError, TypeError, ValueError):
            available = False
        print(
            json.dumps(
                {
                    "available": available,
                    "backend": (f"{type(backend).__module__}.{type(backend).__name__}"),
                },
                separators=(",", ":"),
            )
        )
        return 0 if available else 1
    if arguments[:1] == ["--connector-cli"]:
        from .cli import main as connector_main

        return connector_main(arguments[1:])
    if arguments[:1] == ["--jupyter-spool"]:
        return _create_jupyter_spool(arguments[1:])
    if arguments[:1] == ["--embedded-connector-cli"]:
        if len(arguments) < 2 or arguments[1] != "PIXINSIGHT_PLUGIN":
            print("Unknown embedded connector.", file=sys.stderr)
            return 2
        if not _ensure_embedded_pairing(arguments[1]):
            return 1
        from .cli import main as connector_main

        return connector_main(arguments[2:])
    if len(arguments) >= 2 and arguments[0] == "--run-integration":
        if arguments[1] == "ds9":
            from .integrations.ds9 import main as integration_main

            connection_type = "DS9_PLUGIN"
        elif arguments[1] == "siril":
            from .integrations.siril import main as integration_main

            connection_type = "SIRIL_PLUGIN"
        elif arguments[1] == "jupyter":
            return _run_jupyter_upload(arguments[2:])
        else:
            print("Unknown embedded integration.", file=sys.stderr)
            return 2
        if not _ensure_embedded_pairing(connection_type):
            return 1
        return integration_main(list(arguments[2:]))
    return None


def _setup_executable() -> str:
    if getattr(sys, "frozen", False):
        return os.path.abspath(sys.executable)
    invoked = Path(sys.argv[0])
    if invoked.name.startswith("astronomy-cloud-setup") and invoked.is_file():
        return os.path.abspath(os.fspath(invoked))
    return shutil.which("astronomy-cloud-setup") or "astronomy-cloud-setup"


def _ensure_embedded_pairing(
    connection_type: str,
    *,
    credential_key: str = "default",
) -> bool:
    import webbrowser

    from .client import AstronomyCloudClient
    from .errors import AstronomyCloudError

    try:
        with AstronomyCloudClient(
            connection_type=connection_type,
            credential_key=credential_key,
        ) as client:
            if client.has_credentials():
                return True
            authorization = client.begin_device_authorization()
            verification_url = (
                authorization.verification_uri_complete
                or authorization.verification_uri
            )
            print("Connect Astronomy Cloud in the browser to continue.")
            print(f"Open: {verification_url}")
            print(f"Code: {authorization.user_code}")
            webbrowser.open(verification_url)
            client.complete_device_authorization(authorization)
            print("Astronomy Cloud connector paired.")
            return True
    except (AstronomyCloudError, OSError) as error:
        print(str(error), file=sys.stderr)
        return False


def _create_jupyter_spool(arguments: Sequence[str]) -> int:
    parser = argparse.ArgumentParser(add_help=False)
    parser.add_argument("--suffix", default=".fits")
    try:
        options = parser.parse_args(arguments)
        from .client import AstronomyCloudClient

        with AstronomyCloudClient(
            connection_type="JUPYTER_EXTENSION",
            credential_key="jupyter",
        ) as client:
            print(client.create_spool_path(suffix=options.suffix))
        return 0
    except (OSError, ValueError) as error:
        print(str(error), file=sys.stderr)
        return 1


def _run_jupyter_upload(arguments: Sequence[str]) -> int:
    parser = argparse.ArgumentParser(add_help=False)
    parser.add_argument("path")
    parser.add_argument("--name")
    parser.add_argument("--source-key")
    parser.add_argument("--target-name")
    parser.add_argument("--project-kind")
    parser.add_argument("--observed-at")
    parser.add_argument("--frame-type")
    parser.add_argument("--project-id")
    parser.add_argument("--session-id")
    parser.add_argument("--ephemeral", action="store_true")
    try:
        options = parser.parse_args(arguments)
        from .client import AstronomyCloudClient
        from .errors import AstronomyCloudError, TransferQueuedError
        from .transfers import assert_unlinked_path

        with AstronomyCloudClient(
            connection_type="JUPYTER_EXTENSION",
            credential_key="jupyter",
        ) as client:
            path = Path(options.path).expanduser()
            safe_path = assert_unlinked_path(path)
            if options.ephemeral:
                spool = client.create_spool_path(suffix=".fits").parent
                safe_spool = assert_unlinked_path(spool)
                if (
                    safe_path.parent.resolve(strict=True)
                    != safe_spool.resolve(strict=True)
                ):
                    raise ValueError(
                        "Generated notebook files must use the durable connector spool."
                    )
            if not client.has_credentials() and not _ensure_embedded_pairing(
                "JUPYTER_EXTENSION",
                credential_key="jupyter",
            ):
                return 1
            result = client.upload_file(
                safe_path,
                source_type="JUPYTER_EXTENSION",
                source_key=options.source_key,
                relative_path=options.name or path.name,
                name=options.name,
                target_name=options.target_name,
                project_kind=options.project_kind,
                observed_at=options.observed_at,
                frame_type=options.frame_type,
                project_id=options.project_id,
                session_id=options.session_id,
                _delete_source_on_completion=options.ephemeral,
            )
        print(f"Uploaded asset {result.asset_id}.")
        return 0
    except TransferQueuedError as error:
        print(
            f"Upload queued for retry ({error.code}).",
            file=sys.stderr,
        )
        return 75
    except (AstronomyCloudError, OSError, ValueError) as error:
        print(str(error), file=sys.stderr)
        return 1


def _ready_message(integration: str, *, already_installed: bool = False) -> str:
    label = _LABELS[integration]
    state = "is already configured" if already_installed else "is ready"
    if integration in {"ds9", "siril", "pixinsight", "jupyter"}:
        return (
            f"{label} {state}. Your browser will open on the first upload to "
            "connect Astronomy Cloud."
        )
    return f"{label} {state}."


if __name__ == "__main__":
    raise SystemExit(main())
