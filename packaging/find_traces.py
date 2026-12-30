"""指定した文字列（UTF-8 か UTF-16）を含むファイルを列挙する。大文字と小文字は区別しない。"""

import sys
from pathlib import Path

root, *texts = sys.argv[1:]
patterns = [t.lower().encode(e) for t in set(texts) for e in ("utf-8", "utf-16-le")]
for file in Path(root).rglob("*"):
    if file.is_file():
        data = file.read_bytes().lower()
        if any(p in data for p in patterns):
            print(file.relative_to(root))
