import json
import subprocess
import sys
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
from package import DESKTOP
EXCLUDED_TOP_DIRS = {"bin", "obj", "dist", ".decompiled", ".vs", ".dotnet"}


def read_version() -> str:
    manifest = json.loads((ROOT / "SharedRewardRps.json").read_text(encoding="utf-8"))
    return manifest["version"]


def main() -> int:
    version = read_version()

    # Ensure player release zip is freshly built first
    res = subprocess.run([sys.executable, str(ROOT / "scripts" / "package.py")], cwd=str(ROOT))
    if res.returncode != 0:
        return res.returncode

    player_zip = ROOT / "dist" / f"SharedRewardRps_v{version}.zip"
    if not player_zip.exists():
        print(f"[Error] Missing player release zip: {player_zip}")
        return 1

    handoff_name = f"Sts2SharedRewardRps_Project_Handoff_v{version}"
    out_zip = DESKTOP / f"{handoff_name}.zip"
    if out_zip.exists():
        out_zip.unlink()

    file_count = 0
    with zipfile.ZipFile(out_zip, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for path in sorted(ROOT.rglob("*")):
            if not path.is_file():
                continue
            rel = path.relative_to(ROOT)
            if any(part in EXCLUDED_TOP_DIRS | {".git", "__pycache__"} for part in rel.parts):
                continue
            arcname = f"{handoff_name}/repo/{rel.as_posix()}"
            zf.write(path, arcname)
            file_count += 1

        # Include ready-to-send player installer package alongside the clean git repo
        zf.write(player_zip, f"{handoff_name}/release/{player_zip.name}")
        file_count += 1

    print(f"[OK] Created handoff archive: {out_zip} ({out_zip.stat().st_size} bytes, {file_count} files)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
