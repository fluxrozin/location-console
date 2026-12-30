import asyncio
from types import SimpleNamespace

import pytest

from location_console_host import session as module
from location_console_host.devices import DeviceDescription, describe
from location_console_host.errors import HostError
from location_console_host.session import DeviceInfo, PmdBackend


class FakeLockdown:
    def __init__(self, paired=True, version="18.6", developer_mode=True):
        self.paired = paired
        self.product_version = version
        self.product_type = "iPhone17,1"
        self.display_name = "iPhone 16 Pro"
        self.all_values = {"DeviceName": "テスト用", "ProductType": "iPhone17,1", "ProductVersion": version}
        self.developer_mode = developer_mode
        self.closed = False

    async def get_developer_mode_status(self):
        return self.developer_mode

    async def close(self):
        self.closed = True


@pytest.fixture
def connect(monkeypatch):
    """usbmux への接続を置き換え、渡された引数を記録する。"""

    def install(lockdown):
        requests = []

        async def create(**kwargs):
            requests.append(kwargs)
            return lockdown

        monkeypatch.setattr(module, "create_using_usbmux", create)
        return requests

    return install


async def test_connects_over_usb_without_prompting(connect):
    lockdown = FakeLockdown()
    requests = connect(lockdown)
    assert await PmdBackend().read_info("udid", pair=False) == DeviceInfo(
        "iPhone17,1", "18.6", True, "テスト用", "iPhone 16 Pro"
    )
    assert requests[0]["connection_type"] == "USB"
    assert requests[0]["autopair"] is False
    assert lockdown.closed


async def test_read_info_reports_old_ios_instead_of_failing(connect):
    connect(FakeLockdown(version="17.0", developer_mode=False))
    assert await PmdBackend().read_info("udid", pair=False) == DeviceInfo(
        "iPhone17,1", "17.0", False, "テスト用", "iPhone 16 Pro"
    )


@pytest.mark.parametrize(
    "options,code",
    [
        ({"paired": False}, "NOT_TRUSTED"),
        ({"version": "17.3.1"}, "UNSUPPORTED_IOS"),
        ({"developer_mode": False}, "DEVELOPER_MODE_OFF"),
    ],
)
async def test_open_tunnel_refuses_and_closes(connect, options, code):
    lockdown = FakeLockdown(**options)
    connect(lockdown)
    with pytest.raises(HostError) as e:
        await PmdBackend().open_tunnel("udid", pair=False)
    assert e.value.code == code
    assert lockdown.closed


async def test_failed_tunnel_closes_lockdown(connect, monkeypatch):
    class BrokenTunnel:
        def __init__(self, provider_factory):
            pass

        async def aopen(self):
            raise ConnectionResetError

    lockdown = FakeLockdown()
    connect(lockdown)
    monkeypatch.setattr(module, "UserspaceRsdTunnel", BrokenTunnel)
    with pytest.raises(ConnectionResetError):
        await PmdBackend().open_tunnel("udid", pair=False)
    assert lockdown.closed


class FakeDvt:
    def __init__(self, rsd):
        self.gone = asyncio.Event()
        self.dtx = SimpleNamespace(wait_disconnected=self.gone.wait)

    async def connect(self):
        pass

    async def close(self):
        self.gone.set()


class FakeLocation:
    def __init__(self, dvt):
        pass

    async def connect(self):
        pass


@pytest.fixture
async def backend(monkeypatch):
    monkeypatch.setattr(module, "DvtProvider", FakeDvt)
    monkeypatch.setattr(module, "LocationSimulation", FakeLocation)
    backend = PmdBackend()
    backend._tunnel = SimpleNamespace(rsd=object())
    await backend.open_dvt()
    return backend


async def test_losing_only_dvt_counts_as_disconnect(backend):
    backend._dvt.gone.set()
    await asyncio.wait_for(backend.wait_disconnected(), 2)


async def test_losing_tunnel_counts_as_disconnect(backend):
    backend._tunnel.rsd = None
    await asyncio.wait_for(backend.wait_disconnected(), 2)


async def test_closing_dvt_ourselves_is_not_a_disconnect(backend):
    await backend.close_dvt()
    with pytest.raises(TimeoutError):
        await asyncio.wait_for(backend.wait_disconnected(), 0.8)


async def test_describe_never_prompts_and_keeps_missing_items_empty(monkeypatch):
    lockdown = FakeLockdown(paired=False)
    lockdown.all_values = {"ProductType": "iPhone17,1"}
    lockdown.display_name = None
    requests = []

    async def create(**kwargs):
        requests.append(kwargs)
        return lockdown

    monkeypatch.setattr("location_console_host.devices.create_using_usbmux", create)
    assert await describe("udid") == DeviceDescription(None, "iPhone17,1", None)
    assert requests[0]["autopair"] is False and requests[0]["connection_type"] == "USB"
    assert lockdown.closed
