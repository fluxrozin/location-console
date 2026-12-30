"""模擬 DeviceHost。本物のサーバーに模擬の端末をつなぎ、アプリ側の異常系を試すために使う。"""

import argparse
import asyncio
import os
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))  # -I で起動しても fakes を読めるようにする

from fakes import FakeBackend  # noqa: E402
from pymobiledevice3.exceptions import NotPairedError  # noqa: E402

from location_console_host.__main__ import serve  # noqa: E402
from location_console_host.devices import DeviceDescription, UsbDevice  # noqa: E402
from location_console_host.errors import HostError  # noqa: E402
from location_console_host.server import Server  # noqa: E402

SCENARIOS = [
    "normal", "two-devices", "untrusted", "reject-b", "slow-set", "hang", "stderr-flood",
    "crash-on-set", "unplug-after-set", "clear-fails", "noisy",
]  # fmt: skip


class World:
    def __init__(self, scenario: str, trace: Path | None) -> None:
        self.scenario = scenario
        self.trace = trace
        self.trusted = scenario != "untrusted"
        self.devices = [UsbDevice("FAKE-1")] + ([UsbDevice("FAKE-2")] if scenario == "two-devices" else [])
        self.sets = 0

    async def list(self) -> list[UsbDevice]:
        return list(self.devices)

    async def describe(self, udid: str) -> DeviceDescription:
        return DeviceDescription(f"模擬 iPhone {udid[-1]}", "iPhone（模擬）", "18.6")


class ScenarioBackend(FakeBackend):
    def __init__(self, world: World) -> None:
        super().__init__()
        self.world = world
        self.set_delay = 1.5 if world.scenario == "slow-set" else 0.0

    async def open_tunnel(self, udid, pair):
        self.world.trusted |= pair
        if not self.world.trusted:
            raise NotPairedError()
        if self.world.scenario == "noisy":
            print("ライブラリの出力")
            os.write(1, b"raw output\n")
        return await super().open_tunnel(udid, pair)

    async def set(self, lat, lon):
        self._trace("set")
        self.world.sets += 1
        match self.world.scenario:
            case "crash-on-set":
                os._exit(3)
            case "hang":
                time.sleep(3600)  # イベントループごと止まった状態
            case "stderr-flood":
                sys.stderr.write("x" * 1_500_000)
                sys.stderr.flush()
            case "reject-b" if self.world.sets % 2 == 0:
                raise HostError("DEVICE_REJECTED", "iPhone が要求を拒否しました。")
            case "unplug-after-set":
                asyncio.get_running_loop().call_later(1.5, self._unplug)
        await super().set(lat, lon)

    async def clear(self):
        self._trace("clear")
        if self.world.scenario == "clear-fails":
            raise TimeoutError
        await super().clear()

    def _unplug(self) -> None:
        devices, self.world.devices = self.world.devices, []
        self.disconnect()
        asyncio.get_running_loop().call_later(6, setattr, self.world, "devices", devices)

    def _trace(self, name: str) -> None:
        if self.world.trace:
            with self.world.trace.open("a") as f:
                f.write(name + "\n")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--scenario", choices=SCENARIOS, default="normal")
    parser.add_argument("--trace", type=Path)
    args = parser.parse_args()
    world = World(args.scenario, args.trace)
    serve(lambda send: Server(send, world.list, world.describe, lambda: ScenarioBackend(world), poll_interval=0.2))
