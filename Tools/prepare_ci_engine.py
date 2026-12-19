#!/usr/bin/env python3
"""Prepare the pinned engine and the official release reference used by the build gate."""
from pathlib import Path
import subprocess

from check_engine_compatibility import ROOT, find_git, read_contract

OFFICIAL_ENGINE = "https://github.com/space-wizards/RobustToolbox.git"


def prepare(root: Path = ROOT) -> None:
    root = root.resolve()
    version = read_contract(root)["official_engine_version"]
    git = find_git()
    update = [git, "-C", str(root), "submodule", "update", "--init", "--recursive"]
    try:
        subprocess.run(update, check=True)
    except subprocess.CalledProcessError as error:
        # A timed-out fetch of an exact nested gitlink can leave the clone initialized.
        # Retry once with the same pins. A missing commit must still fail the build.
        if error.returncode != 128:
            raise
        print("Retrying pinned submodule checkout after git exit 128", flush=True)
        subprocess.run(update, check=True)
    release = f"refs/tags/v{version}"
    subprocess.run([git, "-C", str(root / "RobustToolbox"), "fetch", "--no-tags",
                    OFFICIAL_ENGINE, f"+{release}:{release}"], check=True)


if __name__ == "__main__":
    prepare()
