import argparse
import json
import re
import shutil
import subprocess
import sys
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
APP_ID = "2868840"
RITSULIB_WORKSHOP_ID = "3747602295"


def find_dotnet() -> str:
    found = shutil.which("dotnet")
    if found:
        return found
    return r"C:\Program Files\dotnet\dotnet.exe"


def get_desktop() -> Path:
    return Path(subprocess.check_output(
        ["powershell.exe", "-NoProfile", "-Command",
         "[Console]::OutputEncoding=[Text.Encoding]::UTF8; [Environment]::GetFolderPath('DesktopDirectory')"],
        encoding="utf-8-sig").strip())


DESKTOP = get_desktop()


def detect_steam_paths() -> tuple[Path | None, Path | None]:
    steam_roots: list[Path] = []
    game_candidates: list[Path] = []
    try:
        import winreg
        reg_queries = [
            (winreg.HKEY_LOCAL_MACHINE, rf"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App {APP_ID}", "InstallLocation"),
            (winreg.HKEY_LOCAL_MACHINE, rf"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Steam App {APP_ID}", "InstallLocation"),
        ]
        for hive, subkey, name in reg_queries:
            try:
                with winreg.OpenKey(hive, subkey) as key:
                    val, _ = winreg.QueryValueEx(key, name)
                    if val:
                        game_candidates.append(Path(val))
            except OSError:
                pass
        for hive, subkey, name in [
            (winreg.HKEY_CURRENT_USER, r"Software\Valve\Steam", "SteamPath"),
            (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
            (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\Valve\Steam", "InstallPath"),
        ]:
            try:
                with winreg.OpenKey(hive, subkey) as key:
                    val, _ = winreg.QueryValueEx(key, name)
                    if val:
                        steam_roots.append(Path(val))
            except OSError:
                pass
    except ImportError:
        pass

    libraries: list[Path] = []
    for steam in steam_roots:
        for rel in ("steamapps/libraryfolders.vdf", "config/libraryfolders.vdf"):
            vdf = steam / rel
            if vdf.is_file():
                text = vdf.read_text(encoding="utf-8", errors="ignore")
                for match in re.finditer(r'^\s*"path"\s+"([^"]+)"', text, re.MULTILINE):
                    libraries.append(Path(match.group(1).replace("\\\\", "\\")))
                for match in re.finditer(r'^\s*"\d+"\s+"([A-Za-z]:[^"]+)"', text, re.MULTILINE):
                    libraries.append(Path(match.group(1).replace("\\\\", "\\")))
        libraries.append(steam)

    for lib in libraries:
        game_candidates.append(lib / "steamapps" / "common" / "Slay the Spire 2")

    game_dir = next((p for p in game_candidates if (p / "SlayTheSpire2.exe").is_file()), None)

    lib_candidates: list[Path] = []
    if game_dir:
        lib_candidates.append(game_dir / "mods" / "STS2-RitsuLib")
        lib_candidates.append(game_dir.parent.parent / "workshop" / "content" / APP_ID / RITSULIB_WORKSHOP_ID)
    for lib in libraries:
        lib_candidates.append(lib / "steamapps" / "workshop" / "content" / APP_ID / RITSULIB_WORKSHOP_ID)

    ritsu_dir = next((p for p in lib_candidates if (p / "RitsuLib.References.props").is_file()), None)
    return game_dir, ritsu_dir


def read_version() -> str:
    manifest = json.loads((ROOT / "SharedRewardRps.json").read_text(encoding="utf-8"))
    return manifest["version"]


def write_crlf_utf8_no_bom(src: Path, dst: Path) -> None:
    text = src.read_text(encoding="utf-8-sig").replace("\r\n", "\n").replace("\r", "\n")
    dst.parent.mkdir(parents=True, exist_ok=True)
    with dst.open("wb") as f:
        f.write(text.replace("\n", "\r\n").encode("utf-8"))


def write_crlf_utf8_bom(src: Path, dst: Path) -> None:
    text = src.read_text(encoding="utf-8-sig").replace("\r\n", "\n").replace("\r", "\n")
    dst.parent.mkdir(parents=True, exist_ok=True)
    with dst.open("wb") as f:
        f.write(text.replace("\n", "\r\n").encode("utf-8-sig"))


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--no-desktop", action="store_true", help="Do not copy the packaged zip to Desktop.")
    parser.add_argument("--game-dir", default="", help="Override Slay the Spire 2 game directory.")
    parser.add_argument("--ritsulib-dir", default="", help="Override STS2-RitsuLib directory.")
    args = parser.parse_args(argv)

    version = read_version()
    detected_game, detected_ritsu = detect_steam_paths()
    game_dir = args.game_dir or (str(detected_game) if detected_game else "")
    ritsu_dir = args.ritsulib_dir or (str(detected_ritsu) if detected_ritsu else "")

    cmd = [find_dotnet(), "build", str(ROOT / "SharedRewardRps.csproj"), "--configuration", "Release", "-p:NuGetAudit=false"]
    if game_dir:
        cmd.append(f"-p:Sts2GameDir={game_dir}")
    if ritsu_dir:
        cmd.append(f"-p:RitsuLibDir={ritsu_dir}")

    print(f"[Package] Building Release for SharedRewardRps v{version}...")
    res = subprocess.run(cmd, cwd=str(ROOT), capture_output=True, text=True)
    if res.returncode != 0:
        print(res.stdout)
        print(res.stderr)
        return res.returncode

    rel_dir = ROOT / "bin" / "Release" / "net9.0"
    dll = rel_dir / "SharedRewardRps.dll"
    manifest = rel_dir / "SharedRewardRps.json"
    if not dll.exists() or not manifest.exists():
        print("[Error] Missing Release outputs!")
        return 1

    pkg_name = f"SharedRewardRps_v{version}"
    dist_dir = ROOT / "dist"
    stage_dir = dist_dir / pkg_name
    if stage_dir.exists():
        shutil.rmtree(stage_dir)

    (stage_dir / "mod").mkdir(parents=True, exist_ok=True)
    shutil.copy2(dll, stage_dir / "mod" / "SharedRewardRps.dll")
    shutil.copy2(manifest, stage_dir / "mod" / "SharedRewardRps.json")

    installer_dir = ROOT / "installer"
    for fname in ["一键安装.bat", "一键卸载.bat", "安装说明.txt"]:
        write_crlf_utf8_no_bom(installer_dir / fname, stage_dir / fname)

    # Windows PowerShell 5 needs a UTF-8 BOM + CRLF for Chinese text.
    write_crlf_utf8_bom(installer_dir / "Manage-Mod.ps1", stage_dir / "Manage-Mod.ps1")

    zip_path = dist_dir / f"{pkg_name}.zip"
    if zip_path.exists():
        zip_path.unlink()

    with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for path in sorted(stage_dir.rglob("*")):
            if path.is_file():
                arcname = f"{pkg_name}/{path.relative_to(stage_dir).as_posix()}"
                zf.write(path, arcname)

    print(f"[OK] Packaged: {zip_path} ({zip_path.stat().st_size} bytes)")
    if not args.no_desktop:
        desktop_zip = DESKTOP / f"{pkg_name}.zip"
        shutil.copy2(zip_path, desktop_zip)
        print(f"[OK] Copied to Desktop: {desktop_zip}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
