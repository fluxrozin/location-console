"""DeviceHost の起動。標準入出力で JSON Lines をやり取りする。"""

import asyncio
import json
import os
import sys
import threading
from collections.abc import AsyncIterator, Callable
from typing import Any

from location_console_host.devices import describe, list_usb_devices
from location_console_host.server import Server
from location_console_host.session import PmdBackend

Send = Callable[[dict[str, Any]], None]


def serve(make_server: Callable[[Send], Server]) -> None:
    """入力が終わるまで動き、プロセスを終える。戻らない。"""
    send = _take_stdout()
    with asyncio.Runner(loop_factory=asyncio.SelectorEventLoop) as runner:
        try:
            runner.run(_run(make_server, send))
        finally:
            # 標準入力を待つスレッドや、応答しない後片付けに、終了を妨げさせない。
            os._exit(0)


async def _run(make_server: Callable[[Send], Server], send: Send) -> None:
    await make_server(send).run(_lines())


def _take_stdout() -> Send:
    """本来の標準出力を JSON 専用に確保し、ライブラリの出力は標準エラーへ回す。"""
    output = os.fdopen(os.dup(1), "wb", buffering=0)
    os.dup2(2, 1)
    sys.stdout = sys.stderr

    def send(message: dict[str, Any]) -> None:
        data = memoryview(json.dumps(message, ensure_ascii=False).encode() + b"\n")
        try:
            while data:
                data = data[output.write(data) :]
        except OSError:
            pass  # 親が終了している。解除と終了は続ける。

    return send


async def _lines() -> AsyncIterator[bytes]:
    """Windows の SelectorEventLoop は標準入力を待てないので、専用のスレッドで読む。"""
    loop = asyncio.get_running_loop()
    queue: asyncio.Queue[bytes | None] = asyncio.Queue()

    def read() -> None:
        try:
            for line in iter(sys.stdin.buffer.readline, b""):
                loop.call_soon_threadsafe(queue.put_nowait, line)
        except OSError:
            pass
        loop.call_soon_threadsafe(queue.put_nowait, None)

    threading.Thread(target=read, daemon=True).start()
    while (line := await queue.get()) is not None:
        yield line


if __name__ == "__main__":
    serve(lambda send: Server(send, list_usb_devices, describe, PmdBackend))
