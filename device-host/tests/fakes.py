import asyncio

from location_console_host.session import DeviceInfo


class FakeBackend:
    """端末の代わり。呼び出しの順序と、指定した失敗を再現する。"""

    def __init__(self):
        self.calls = []
        self.locations = []
        self.info = DeviceInfo("iPhone17,1", "18.6", True)
        self.set_error = None
        self.clear_error = None
        self.open_dvt_error = None
        self.set_delay = 0.0
        self.on_pair = lambda pair: None
        self._gone = asyncio.Event()

    def disconnect(self):
        self._gone.set()

    async def read_info(self, udid, pair):
        self.calls.append("read_info")
        return self.info

    async def open_tunnel(self, udid, pair):
        self.calls.append("open_tunnel")
        self.on_pair(pair)
        return self.info

    async def open_dvt(self):
        self.calls.append("open_dvt")
        if self.open_dvt_error:
            raise self.open_dvt_error

    async def set(self, lat, lon):
        self.calls.append("set")
        self.locations.append((lat, lon))
        await asyncio.sleep(self.set_delay)
        if self.set_error:
            raise self.set_error

    async def clear(self):
        self.calls.append("clear")
        if self.clear_error:
            raise self.clear_error

    async def close_dvt(self):
        self.calls.append("close_dvt")

    async def close_tunnel(self):
        self.calls.append("close_tunnel")

    async def wait_disconnected(self):
        await self._gone.wait()
