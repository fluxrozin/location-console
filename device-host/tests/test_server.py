import asyncio
import contextlib
import json

import pytest
from pymobiledevice3.exceptions import ConnectionFailedToUsbmuxdError

from fakes import FakeBackend
from location_console_host.devices import DeviceDescription, UsbDevice
from location_console_host.errors import HostError
from location_console_host.server import Server

SALT = "ab" * 32
X = "00008150-000A1B2C3D4E5F60"
Y = "00008150-111122223333AAAA"


class Harness:
    def __init__(self, *udids, **options):
        self.sent = []
        self.udids = list(udids)
        self.backends = []
        self.prepare = lambda backend: None
        self.list_error = None
        self.described = []
        self.describe_error = None
        self.server = Server(self.sent.append, self._list, self._describe, self._backend, poll_interval=0.01, **options)
        self._id = 0

    async def _list(self):
        if self.list_error:
            raise self.list_error
        return [UsbDevice(u) for u in self.udids]

    async def _describe(self, udid):
        self.described.append(udid)
        if self.describe_error:
            raise self.describe_error
        return DeviceDescription("テスト用", "iPhone", "18.6")

    def _backend(self):
        backend = FakeBackend()
        self.prepare(backend)
        self.backends.append(backend)
        return backend

    async def call(self, method, **params):
        self._id += 1
        request_id = self._id
        await self.server.handle(json.dumps({"id": request_id, "method": method, "params": params}).encode())
        return next(m for m in self.sent if m.get("id") == request_id)

    async def start(self):
        assert (await self.call("hello", protocol=1, salt=SALT))["ok"]
        return (await self.call("device.list"))["result"]["devices"]

    async def open(self, index=0, **params):
        devices = await self.start()
        return (await self.call("device.open", deviceId=devices[index]["deviceId"], **params))["result"]["sessionId"]

    def events(self, name):
        return [m for m in self.sent if m.get("event") == name]

    async def until(self, condition):
        async with asyncio.timeout(3):
            while not condition():
                await asyncio.sleep(0.005)


@pytest.fixture
async def make():
    made = []

    def create(*udids, **options):
        made.append(Harness(*udids, **options))
        return made[-1]

    yield create
    for harness in made:
        with contextlib.suppress(Exception):
            await harness.server.shutdown()


async def test_happy_path(make):
    h = make(X)
    session = await h.open()
    first = await h.call("location.set", sessionId=session, latitude=35.5, longitude=139.5)
    assert first["ok"] and first["result"] == {"sessionId": session, "status": "set_acknowledged"}
    await h.call("location.set", sessionId=session, latitude=-33.5, longitude=151.5)
    cleared = await h.call("location.clear", sessionId=session)
    assert cleared["result"] == {"sessionId": session, "status": "clear_sent"}
    assert h.backends[0].locations == [(35.5, 139.5), (-33.5, 151.5)]


async def test_open_returns_device(make):
    h = make(X)
    devices = await h.start()
    result = (await h.call("device.open", deviceId=devices[0]["deviceId"]))["result"]
    assert result["device"]["deviceId"] == devices[0]["deviceId"]
    assert result["device"]["fingerprint"] == devices[0]["fingerprint"]
    assert result["device"]["iosVersion"] == "18.6"


async def test_open_sends_no_location(make):
    h = make(X)
    session = await h.open()
    closed = await h.call("device.close", sessionId=session)
    assert closed["result"] == {"status": "closed", "location": "idle"}
    assert not {"set", "clear"} & set(h.backends[0].calls)


async def test_requests_before_hello_and_wrong_version(make):
    h = make(X)
    assert (await h.call("device.list"))["error"]["code"] == "BAD_REQUEST"
    assert (await h.call("hello", protocol=2, salt=SALT))["error"]["code"] == "BAD_REQUEST"
    assert (await h.call("hello", protocol=1, salt="short"))["error"]["code"] == "BAD_REQUEST"
    assert (await h.call("hello", protocol=1, salt=SALT))["result"]["protocol"] == 1


async def test_bad_lines_are_answered_and_survived(make):
    h = make(X)
    await h.start()
    for line in (b"{", b"[]", b'{"method":"x"}'):
        await h.server.handle(line)
        assert h.sent[-1]["id"] is None
        assert h.sent[-1]["error"]["code"] == "BAD_REQUEST"
    assert (await h.call("nope"))["error"]["code"] == "BAD_REQUEST"
    assert (await h.call("device.open"))["error"]["code"] == "BAD_REQUEST"
    assert (await h.call("device.list"))["ok"]


@pytest.mark.parametrize("lat", [float("nan"), 91, True, "35", None])
async def test_invalid_coordinates_never_reach_device(make, lat):
    h = make(X)
    session = await h.open()
    reply = await h.call("location.set", sessionId=session, latitude=lat, longitude=1)
    assert reply["error"]["code"] == "INVALID_COORDINATE"
    assert reply["error"]["location"] == "idle"
    assert "set" not in h.backends[0].calls


async def test_stale_session_is_refused(make):
    h = make(X)
    old = await h.open()
    new = await h.open()
    assert old != new
    for method, extra in (("location.set", {"latitude": 1, "longitude": 1}), ("location.clear", {}), ("device.close", {})):
        reply = await h.call(method, sessionId=old, **extra)
        assert reply["error"]["code"] == "STALE_SESSION"
        assert reply["error"]["location"] is None
    assert "close_tunnel" in h.backends[0].calls
    assert not {"set", "clear"} & set(h.backends[1].calls)


async def test_operations_are_serialised(make):
    h = make(X)
    h.prepare = lambda b: setattr(b, "set_delay", 0.05)
    session = await h.open()
    listing = None

    async def list_during_set():
        nonlocal listing
        await asyncio.sleep(0.01)
        await h.call("device.list")
        listing = "clear" not in h.backends[0].calls

    await asyncio.gather(
        h.call("location.set", sessionId=session, latitude=1, longitude=1),
        h.call("location.clear", sessionId=session),
        list_during_set(),
    )
    calls = h.backends[0].calls
    assert calls.index("set") < calls.index("clear")
    assert listing, "一覧の取得は端末の操作を待たない"
    assert [m["result"]["status"] for m in h.sent if "status" in m.get("result", {})] == ["set_acknowledged", "clear_sent"]


async def test_disconnect_event_once_with_unknown(make):
    h = make(X)
    session = await h.open()
    await h.call("location.set", sessionId=session, latitude=1, longitude=1)
    h.backends[0].disconnect()
    await h.until(lambda: h.events("device.disconnected"))
    reply = await h.call("location.clear", sessionId=session)
    assert reply["error"]["code"] == "DEVICE_DISCONNECTED"
    assert reply["error"]["location"] == "unknown"
    await asyncio.sleep(0.05)
    assert h.events("device.disconnected") == [
        {"event": "device.disconnected", "sessionId": session, "location": "unknown"}
    ]


async def test_set_timeout_reports_lost_connection_once(make):
    h = make(X, set_timeout=0.02)
    h.prepare = lambda b: setattr(b, "set_delay", 5)
    session = await h.open()
    reply = await h.call("location.set", sessionId=session, latitude=1, longitude=1)
    assert (reply["error"]["code"], reply["error"]["location"]) == ("TIMEOUT", "unknown")
    await asyncio.sleep(0.03)
    assert len(h.events("device.disconnected")) == 1


async def test_replug_can_open_again(make):
    h = make(X)
    session = await h.open()
    await h.call("location.set", sessionId=session, latitude=1, longitude=1)
    h.udids.clear()
    h.backends[0].disconnect()
    await h.until(lambda: any(e["devices"] == [] for e in h.events("device.listChanged")))
    h.udids.append(X)
    await h.until(lambda: h.events("device.listChanged")[-1]["devices"])
    again = await h.open()
    assert h.backends[1].locations == [], "再接続だけでは送らない"
    assert (await h.call("location.clear", sessionId=again))["ok"]


async def test_fast_replug_is_announced(make):
    """1 秒未満の抜き差しでは一覧が変わらない。それでも UI が再接続できるよう、もう一度知らせる。"""
    h = make(X)
    await h.open()
    before = len(h.events("device.listChanged"))
    h.backends[0].disconnect()
    await h.until(lambda: len(h.events("device.listChanged")) > before)
    assert h.events("device.listChanged")[-1]["devices"]


async def test_reopened_device_still_counts_as_unresolved(make):
    h = make(X)
    session = await h.open()
    await h.call("location.set", sessionId=session, latitude=1, longitude=1)
    h.backends[0].disconnect()
    await h.until(lambda: h.events("device.disconnected"))
    h.prepare = lambda b: setattr(b, "set_error", HostError("DEVICE_REJECTED", "拒否"))
    again = await h.open()
    reply = await h.call("location.set", sessionId=again, latitude=2, longitude=2)
    assert reply["error"]["location"] == "unknown"
    assert await h.server.shutdown() == "clear_sent"


async def test_error_carries_location(make):
    h = make(X)
    session = await h.open()
    await h.call("location.set", sessionId=session, latitude=1, longitude=1)
    h.backends[0].set_error = HostError("DEVICE_REJECTED", "拒否")
    reply = await h.call("location.set", sessionId=session, latitude=2, longitude=2)
    assert reply["error"] == {"code": "DEVICE_REJECTED", "message": "拒否", "retryable": True, "location": "set"}


async def test_failed_clear_can_be_retried_on_a_fresh_channel(make):
    h = make(X)
    session = await h.open()
    await h.call("location.set", sessionId=session, latitude=1, longitude=1)
    h.backends[0].clear_error = TimeoutError()
    assert (await h.call("location.clear", sessionId=session))["error"]["location"] == "unknown"
    h.backends[0].clear_error = None
    assert (await h.call("location.clear", sessionId=session))["ok"]
    assert h.backends[0].calls.count("open_dvt") == 2


async def test_pair_is_only_on_request(make):
    h = make(X)
    pairs = []
    h.prepare = lambda b: setattr(b, "on_pair", pairs.append)
    await h.open()
    await h.open(pair=True)
    assert pairs == [False, True]


async def test_two_devices_have_stable_tokens(make):
    h = make(X, Y)
    first = await h.start()
    assert len({d["deviceId"] for d in first}) == 2
    h.udids.reverse()
    second = (await h.call("device.list"))["result"]["devices"]
    assert {d["deviceId"]: d["fingerprint"] for d in first} == {d["deviceId"]: d["fingerprint"] for d in second}


async def test_unchanged_list_is_not_repeated(make):
    h = make(X)
    await h.start()
    await asyncio.sleep(0.08)
    assert len(h.events("device.listChanged")) <= 1


async def test_locked_or_untrusted_device_is_still_listed(make):
    h = make(X)
    h.describe_error = HostError("NOT_TRUSTED", "")
    devices = await h.start()
    assert [(d["name"], d["model"], d["iosVersion"]) for d in devices] == [(None, None, None)]


async def test_usb_service_failure_is_reported_and_recovers(make):
    h = make(X)
    h.list_error = ConnectionFailedToUsbmuxdError()
    await h.call("hello", protocol=1, salt=SALT)
    await h.until(lambda: h.events("device.listChanged"))
    assert h.events("device.listChanged")[-1]["error"]["code"] == "USB_SERVICE_UNAVAILABLE"
    h.list_error = None
    await h.until(lambda: h.events("device.listChanged")[-1]["devices"])


async def test_no_udid_in_output(make):
    h = make(X)
    session = await h.open()
    h.backends[0].set_error = ValueError(X)
    await h.call("location.set", sessionId=session, latitude=1, longitude=1)
    h.backends[0].disconnect()
    await h.until(lambda: h.events("device.disconnected"))
    text = json.dumps(h.sent)
    assert X not in text and X.replace("-", "") not in text


async def test_end_of_input_interrupts_and_clears(make):
    h = make(X)
    session = await h.open()
    await h.call("location.set", sessionId=session, latitude=1, longitude=1)
    h.backends[0].set_delay = 60

    async def lines():
        yield json.dumps(
            {"id": 99, "method": "location.set", "params": {"sessionId": session, "latitude": 2, "longitude": 2}}
        ).encode()
        await asyncio.sleep(0.02)

    async with asyncio.timeout(2):
        await h.server.run(lines())
    calls = h.backends[0].calls
    assert calls.count("set") == 2 and calls[-1] == "close_tunnel"
    assert calls.count("clear") == 1


async def test_shutdown_request_answers_and_stops(make):
    h = make(X)
    session = await h.open()
    await h.call("location.set", sessionId=session, latitude=1, longitude=1)

    async def lines():
        yield b'{"id":50,"method":"shutdown"}'
        await asyncio.Event().wait()

    async with asyncio.timeout(2):
        await h.server.run(lines())
    assert next(m for m in h.sent if m.get("id") == 50)["result"] == {"status": "closed", "location": "clear_sent"}


async def test_shutdown_gives_up_after_limit(make):
    h = make(X, shutdown_timeout=0.05)
    session = await h.open()
    await h.call("location.set", sessionId=session, latitude=1, longitude=1)

    async def stuck():
        await asyncio.Event().wait()

    h.backends[0].clear = h.backends[0].close_dvt = h.backends[0].close_tunnel = stuck
    async with asyncio.timeout(1):
        assert await h.server.shutdown() == "unknown"
