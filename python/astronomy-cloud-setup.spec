from pathlib import Path

from PyInstaller.utils.hooks import collect_submodules


root = Path(SPECPATH)
analysis = Analysis(
    [str(root / "src" / "astronomy_cloud_setup.py")],
    pathex=[str(root / "src")],
    binaries=[],
    datas=[
        (str(root / "src" / "astronomy_cloud" / "assets"), "assets"),
        (
            str(root / "src" / "astronomy_cloud" / "assets"),
            "astronomy_cloud/assets",
        ),
    ],
    hiddenimports=collect_submodules("keyring.backends")
    + [
        "astronomy_cloud.cli",
        "astronomy_cloud.integrations.ds9",
        "astronomy_cloud.integrations.pixinsight",
        "astronomy_cloud.integrations.siril",
    ],
    hookspath=[],
    hooksconfig={},
    runtime_hooks=[],
    excludes=[],
    noarchive=False,
    optimize=0,
)
python_archive = PYZ(analysis.pure)

executable = EXE(
    python_archive,
    analysis.scripts,
    analysis.binaries,
    analysis.datas,
    [],
    name="astronomy-cloud-setup",
    debug=False,
    bootloader_ignore_signals=False,
    strip=False,
    upx=True,
    console=True,
    disable_windowed_traceback=False,
    argv_emulation=False,
    target_arch=None,
    codesign_identity=None,
    entitlements_file=None,
)
