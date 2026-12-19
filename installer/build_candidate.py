"""Build a Windows x64 acceptance package from a single Git commit."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import zipfile


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def build(output):
    repo = Path(__file__).resolve().parent.parent
    revision = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=repo, text=True).strip()
    target = output.resolve()
    if target.exists():
        raise FileExistsError(target)
    dotnet = shutil.which("dotnet")
    npm = shutil.which("npm.cmd" if os.name == "nt" else "npm")
    if not dotnet or not npm:
        raise RuntimeError("Build host requires .NET 10 SDK and Node/npm.")
    target.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=target.parent) as work:
        base = Path(work)
        source = base / "source"
        payload = base / "payload"
        snapshot = base / "source.zip"
        subprocess.run(["git", "archive", "--format=zip", "-o", snapshot, revision], cwd=repo, check=True)
        with zipfile.ZipFile(snapshot) as archive:
            archive.extractall(source)
        web = source / "src" / "Web"
        subprocess.run([npm, "ci", "--no-audit", "--no-fund"], cwd=web, check=True)
        subprocess.run([npm, "run", "build"], cwd=web, check=True)
        subprocess.run([dotnet, "run", "--project", "tests/Core.Tests", "-c", "Release"], cwd=source, check=True)
        for component in ("Api", "Agent"):
            subprocess.run([dotnet, "publish", f"src/{component}/{component}.csproj",
                            "-c", "Release", "-r", "win-x64", "--self-contained", "true",
                            "-p:EnableWindowsTargeting=true", "-p:RuntimeFrameworkVersion=10.0.16", "-o", payload / component],
                           cwd=source, check=True)
            if not (payload / component / (component + ".exe")).is_file():
                raise RuntimeError(f"Missing published {component} executable.")
        subprocess.run([dotnet, "publish", "installer/Panel.DatabaseBootstrap/Panel.DatabaseBootstrap.csproj",
                        "-c", "Release", "-r", "win-x64", "--self-contained", "true",
                        "-p:RuntimeFrameworkVersion=10.0.16", "-o", payload / "DatabaseMaintenance"],
                       cwd=source, check=True)
        if not (payload / "DatabaseMaintenance" / "Panel.DatabaseBootstrap.exe").is_file():
            raise RuntimeError("Missing operator database maintenance executable.")
        shutil.copytree(web / "dist", payload / "Api" / "wwwroot", dirs_exist_ok=True)
        shutil.copytree(source / "db", payload / "Api" / "db")
        for name in ("Install-AgentLab.ps1", "Check-Prerequisites.ps1", "Test-Panel2016.ps1"):
            shutil.copy2(source / "installer" / name, payload)
        shutil.copytree(source / "docs", payload / "docs")
        paths = sorted(p for p in payload.rglob("*") if p.is_file())
        manifest = {"commit": revision, "runtime": "win-x64", "purpose": "internal-acceptance",
                    "sha256": {p.relative_to(payload).as_posix(): digest(p) for p in paths}}
        (payload / "manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
        package = Path(shutil.make_archive(str(base / "candidate"), "zip", payload))
        with zipfile.ZipFile(package) as archive:
            bad = archive.testzip()
            if bad:
                raise RuntimeError(f"Invalid ZIP member: {bad}")
        # Claim the final name only after the archive has passed verification.
        os.link(package, target)
    print(f"{digest(target)}  {target.name}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    build(parser.parse_args().output)
