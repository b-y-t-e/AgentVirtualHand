#!/usr/bin/env python3
"""
Buduje msquic.dll (Windows x64, Schannel) z poprawka wycieku pamieci do native/msquic/win-x64/msquic.dll.
Ten plik jest w repo; Directory.Build.targets kladzie go obok exe przy publikacji win-x64 self-contained.

    python tools/build_msquic.py            # zbuduj z aktualnego stanu klonu i podmien DLL w repo
    python tools/build_msquic.py --setup    # tylko przygotuj klon (gdy go nie ma)

Zrodla: pelny klon microsoft/msquic obok repo (domyslnie ..\\msquic, inny: AVH_MSQUIC_SRC), na galezi
avh/v2.6.4 = tag v2.6.4 + dwa commity:
  1. "Free IOCP leak when connection fails to establish" (PR #6333, cherry-pick cf4f25348 z main),
  2. "AVH: build with current MSVC" - bez /analyze (falszywe C28020 przy /WX) i bez profilu PGO (LNK1268).

Wyciek: kazda nieudana proba polaczenia QUIC zostawiala blok odbioru (Windows, IOCP). Hub robi takich
prob tysiace i dochodzil do ~75 GiB pamieci. Poprawki nie ma w zadnym wydaniu (2.5.13, 2.6.4).

Aktualizacja do nowego wydania MsQuic (w klonie):
    git fetch origin --tags
    git rebase --onto v2.6.5 v2.6.4 avh/v2.6.4     # przeniesienie naszych commitow
    git branch -m avh/v2.6.5 && git submodule update --init submodules/xdp-for-windows
    python tools/build_msquic.py                   # i zmienic MSQUIC_BRANCH ponizej
Gdy wydanie bedzie juz mialo poprawke, rebase ja pominie; wtedy cala ta podmiana jest zbedna.

Wymaga: git, CMake, Visual Studio 2022 z narzedziami C++ (Desktop development with C++).
"""

from __future__ import annotations

import argparse
import os
import shutil
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SOURCE = Path(os.environ.get("AVH_MSQUIC_SRC") or ROOT.parent / "msquic")
OUTPUT = ROOT / "native" / "msquic" / "win-x64" / "msquic.dll"

UPSTREAM = "https://github.com/microsoft/msquic.git"
MSQUIC_TAG = "v2.6.4"
MSQUIC_BRANCH = "avh/v2.6.4"
LEAK_FIX_COMMIT = "cf4f2534863306f1c556cead07ba8199875c3c78"  # PR #6333 w main
# Jedyny runtime, dla ktorego mamy poprawiona DLL (build.py, deploy.py).
RID = "win-x64"

ANALYZE_FILES = ["src/bin/CMakeLists.txt", "src/core/CMakeLists.txt", "src/platform/CMakeLists.txt"]


def run(command: list[str], cwd: Path) -> None:
    print("    $ " + " ".join(command), flush=True)
    subprocess.run(command, check=True, cwd=cwd)


def git(*args: str) -> str:
    return subprocess.run(["git", *args], check=True, cwd=SOURCE, capture_output=True, text=True).stdout.strip()


def setup_source() -> None:
    """Pelny klon + galaz avh/... z poprawka; nic nie robi, gdy klon juz jest."""
    if (SOURCE / ".git").exists():
        return
    run(["git", "clone", UPSTREAM, str(SOURCE)], SOURCE.parent)
    run(["git", "switch", "-c", MSQUIC_BRANCH, MSQUIC_TAG], SOURCE)
    run(["git", "cherry-pick", LEAK_FIX_COMMIT], SOURCE)
    for name in ANALYZE_FILES:
        path = SOURCE / name
        text = path.read_text(encoding="utf-8")
        lines = [("# " + line if "PRIVATE /analyze)" in line else line) for line in text.splitlines(keepends=True)]
        path.write_text("".join(lines), encoding="utf-8", newline="")
    run(["git", "rm", "-q", "src/bin/winuser/pgo_x64/msquic.quictls.pgd",
         "src/bin/winuser/pgo_x64/msquic.schannel.pgd"], SOURCE)
    run(["git", "commit", "-q", "-am", "AVH: build with current MSVC (no /analyze, no PGO profile)"], SOURCE)
    run(["git", "submodule", "update", "--init", "submodules/xdp-for-windows"], SOURCE)


def check_source() -> None:
    branch = git("branch", "--show-current")
    if branch != MSQUIC_BRANCH:
        raise SystemExit(f"{SOURCE} jest na galezi '{branch}', oczekiwano '{MSQUIC_BRANCH}'.")
    if git("status", "--porcelain", "--untracked-files=no"):
        raise SystemExit(f"{SOURCE} ma niezacommitowane zmiany - zbuduj z czystego stanu.")
    # Po rebase poprawka moze byc juz w wydaniu (inny hash) - sprawdzamy sam kod.
    datapath = (SOURCE / "src/platform/datapath_winuser.c").read_text(encoding="utf-8").replace("\r\n", "\n")
    if "CxPlatSocketFreeRxIoBlock(IoBlock);\n        CxPlatSocketContextRelease(SocketProc);" not in datapath:
        raise SystemExit(f"{SOURCE} ({branch}) nie zawiera poprawki wycieku (PR #6333).")


def compile_dll() -> Path:
    build = SOURCE / "build" / "avh-win-x64"
    run(["cmake", "-S", ".", "-B", str(build), "-G", "Visual Studio 17 2022", "-A", "x64",
         "-DQUIC_TLS_LIB=schannel", "-DQUIC_EMBED_GIT_HASH=OFF", "-DQUIC_SOURCE_LINK=OFF"], SOURCE)
    run(["cmake", "--build", str(build), "--config", "Release", "--target", "msquic", "--", "-m"], SOURCE)
    return build / "bin" / "Release" / "msquic.dll"


def build() -> Path:
    for tool in ("git", "cmake"):
        if shutil.which(tool) is None:
            raise SystemExit(f"Brak '{tool}' w PATH - potrzebny do zbudowania msquic.dll (patrz tools/build_msquic.py).")
    setup_source()
    check_source()
    print(f"budowanie msquic {git('describe', '--tags')} ({MSQUIC_BRANCH}) -> {OUTPUT}")
    built = compile_dll()
    OUTPUT.parent.mkdir(parents=True, exist_ok=True)
    shutil.copy2(built, OUTPUT)
    return OUTPUT


def ensure_dll() -> Path:
    """Sciezka do poprawionej msquic.dll z repo; buduje ja tylko, gdy jej brak."""
    return OUTPUT if OUTPUT.exists() else build()


def main() -> int:
    parser = argparse.ArgumentParser(description="Buduje msquic.dll z poprawka wycieku pamieci (win-x64).")
    parser.add_argument("--setup", action="store_true", help="tylko przygotuj klon zrodel, bez budowania")
    args = parser.parse_args()
    if args.setup:
        setup_source()
        print(SOURCE)
    else:
        print(build())
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
