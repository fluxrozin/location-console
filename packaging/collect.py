"""配布物に入れるライセンス文と、同じ Release に置くソースを集める。欠けていれば失敗する。

同梱する Python で実行する。使い方は build.ps1 を参照。
"""

import hashlib
import json
import os
import re
import shutil
import sys
import tomllib
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from importlib.metadata import Distribution, distributions
from pathlib import Path

HERE = Path(__file__).parent
EXTRA = HERE / "licenses"  # パッケージに文が入っていない部品の分。公開元から写した
LICENSE_NAME = re.compile(r"licen[cs]e|copying|notice|authors", re.IGNORECASE)
COPYLEFT = re.compile(r"\b[AL]?GPL|\bMPL|General Public|GENERAL PUBLIC|Mozilla")
# 同じリポジトリから出ている NuGet パッケージ
SAME_LICENSE = {"shimskiasharp": "svg.skia", "svg.model": "svg.skia"}


def main() -> None:
    match sys.argv[1:]:
        case ["licenses", site_packages, app, output]:
            licenses(Path(site_packages), Path(app), Path(output))
        case ["sources", site_packages, lock, cache, output]:
            sources(Path(site_packages), Path(lock), Path(cache), Path(output))
        case _:
            sys.exit("使い方: collect.py licenses SITE_PACKAGES APP OUTPUT | sources SITE_PACKAGES LOCK CACHE OUTPUT")


def licenses(site_packages: Path, app: Path, output: Path) -> None:
    missing = []
    for dist in installed(site_packages):
        name = canonical(dist.metadata["Name"])
        if not copy_all(python_texts(dist), output / "python" / f"{name}-{dist.version}") and not extra(name, output / "python"):
            missing.append(f"python: {name}")

    packages = Path(os.environ.get("NUGET_PACKAGES", Path.home() / ".nuget" / "packages"))
    libraries = json.loads((app / "LocationConsole.deps.json").read_text("utf-8"))["libraries"]
    for key, library in libraries.items():
        name, version = key.removeprefix("runtimepack.").lower().split("/")
        if library["type"] == "project":
            continue
        folder = packages / name / version
        texts = [p for p in folder.rglob("*") if p.is_file() and p.suffix.lower() in ("", ".txt", ".md") and LICENSE_NAME.search(p.name)]
        if not copy_all(texts, output / "dotnet" / f"{name}-{version}") and not extra(dotnet_extra(name), output / "dotnet"):
            missing.append(f"dotnet: {name}")
    if missing:
        sys.exit("ライセンス文が見つかりません:\n" + "\n".join(missing))


def python_texts(dist: Distribution) -> list[Path]:
    texts = [Path(dist.locate_file(f)) for f in dist.files or [] if LICENSE_NAME.search(f.name) and f.suffix not in (".py", ".pyc")]
    # 全文を説明文に載せているパッケージもある。
    if not texts and "Permission is hereby granted" in (dist.read_text("METADATA") or ""):
        texts = [Path(dist.locate_file(f)) for f in dist.files or [] if f.name == "METADATA"]
    return [p for p in texts if p.is_file()]


def copy_all(files: list[Path], folder: Path) -> bool:
    used: set[str] = set()
    for file in files:
        name = file.name
        while name.lower() in used:
            name = "_" + name
        used.add(name.lower())
        folder.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(file, folder / name)
    return bool(files)


def dotnet_extra(name: str) -> str:
    if name.startswith("opentk.") and name != "opentk.glwpfcontrol":
        return "opentk"
    return SAME_LICENSE.get(name, name)


def extra(name: str, folder: Path) -> bool:
    file = EXTRA / f"{name}.txt"
    if file.is_file():
        folder.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(file, folder / file.name)
    return file.is_file()


def sources(site_packages: Path, lock: Path, cache: Path, output: Path) -> None:
    locked = {p["name"]: p for p in tomllib.loads(lock.read_text("utf-8"))["package"]}
    wanted, without = [], []
    for dist in installed(site_packages):
        name = canonical(dist.metadata["Name"])
        if name == "location-console-host":
            continue
        if sdist := locked[name].get("sdist"):
            wanted.append(sdist)
        elif COPYLEFT.search(license_summary(dist)):
            sys.exit(f"{name} のソースが見つかりません")
        else:
            without.append(f"{name} {dist.version}")
    cache.mkdir(parents=True, exist_ok=True)
    output.mkdir(parents=True, exist_ok=True)
    with ThreadPoolExecutor(8) as pool:
        for file in pool.map(lambda s: download(s, cache), wanted):
            shutil.copyfile(file, output / file.name)
    print(f"ソース {len(wanted)} 件。ソース配布物がないもの: {', '.join(without) or 'なし'}")


def license_summary(dist: Distribution) -> str:
    meta = dist.metadata
    return " ".join([meta.get("License", ""), meta.get("License-Expression", ""), *(meta.get_all("Classifier") or [])])


def download(sdist: dict[str, str], cache: Path) -> Path:
    file = cache / sdist["url"].rsplit("/", 1)[1]
    expected = sdist["hash"].removeprefix("sha256:")
    if not file.is_file() or sha256(file.read_bytes()) != expected:
        with urllib.request.urlopen(sdist["url"], timeout=60) as response:
            data = response.read()
        if sha256(data) != expected:
            sys.exit(f"ハッシュが一致しません: {file.name}")
        file.write_bytes(data)
    return file


def sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def installed(site_packages: Path) -> list[Distribution]:
    return sorted(distributions(path=[str(site_packages)]), key=lambda d: canonical(d.metadata["Name"]))


def canonical(name: str) -> str:
    return re.sub(r"[-_.]+", "-", name).lower()


if __name__ == "__main__":
    main()
