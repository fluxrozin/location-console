import asyncio

import pytest

from fakes import FakeBackend
from location_console_host.errors import HostError
from location_console_host.session import DeviceSession, SessionState

A = (35.681236, 139.767125)
B = (-33.8568, 151.2153)


async def opened(**options):
    backend = FakeBackend()
    session = DeviceSession(backend, **options)
    await session.open("udid")
    return backend, session


async def wait_for_state(session, state):
    async with asyncio.timeout(1):
        while session.state != state:
            await asyncio.sleep(0.01)


async def test_open_sends_no_location():
    backend, session = await opened()
    assert backend.calls == ["open_tunnel", "open_dvt"]
    assert session.state == SessionState.IDLE


async def test_failed_open_releases_tunnel():
    backend = FakeBackend()
    backend.open_dvt_error = RuntimeError("boom")
    with pytest.raises(HostError):
        await DeviceSession(backend).open("udid")
    assert backend.calls[-1] == "close_tunnel"


async def test_clear_closes_dvt_after_sending():
    backend, session = await opened()
    await session.set(*A)
    await session.clear()
    assert backend.calls[-2:] == ["clear", "close_dvt"]
    assert session.state == SessionState.CLEAR_SENT


async def test_clear_can_leave_dvt_open():
    backend, session = await opened()
    await session.set(*A)
    await session.clear(close_dvt=False)
    assert "close_dvt" not in backend.calls


async def test_set_after_clear_reopens_dvt():
    backend, session = await opened()
    await session.set(*A)
    await session.clear()
    await session.set(*B)
    assert backend.calls[-2:] == ["open_dvt", "set"]
    assert backend.locations == [A, B]


async def test_set_timeout_is_unknown_and_tears_down():
    backend, session = await opened(set_timeout=0.05)
    backend.set_delay = 5
    with pytest.raises(HostError) as e:
        await session.set(*A)
    assert e.value.code == "TIMEOUT"
    assert session.state == SessionState.UNKNOWN
    assert backend.calls.count("set") == 1
    assert backend.calls[-2:] == ["close_dvt", "close_tunnel"]


async def test_disconnect_after_set_is_unknown():
    backend, session = await opened()
    await session.set(*A)
    backend.disconnect()
    await wait_for_state(session, SessionState.UNKNOWN)


async def test_set_after_disconnect_is_rejected():
    backend, session = await opened()
    await session.set(*A)
    backend.disconnect()
    await wait_for_state(session, SessionState.UNKNOWN)
    with pytest.raises(HostError) as e:
        await session.set(*B)
    assert e.value.code == "DEVICE_DISCONNECTED"
    assert backend.locations == [A]


async def test_failed_clear_is_not_clear_sent():
    backend, session = await opened()
    await session.set(*A)
    backend.clear_error = ConnectionResetError()
    with pytest.raises(HostError) as e:
        await session.clear()
    assert e.value.code == "DEVICE_DISCONNECTED"
    assert session.state == SessionState.UNKNOWN


async def test_close_clears_when_location_may_remain():
    backend, session = await opened()
    await session.set(*A)
    await session.close()
    assert backend.calls.index("clear") < backend.calls.index("close_tunnel")
    assert session.state == SessionState.CLEAR_SENT


async def test_close_releases_tunnel_when_clear_fails():
    backend, session = await opened()
    await session.set(*A)
    backend.clear_error = ConnectionResetError()
    await session.close()
    assert backend.calls[-1] == "close_tunnel"
    assert session.state == SessionState.UNKNOWN


async def test_clear_reopens_dvt_when_closed():
    backend, session = await opened()
    await session.set(*A)
    await session.drop_dvt()
    assert session.state == SessionState.UNKNOWN
    await session.clear()
    assert backend.calls[-3:] == ["open_dvt", "clear", "close_dvt"]


async def test_cancel_during_set_is_unknown():
    backend, session = await opened()
    backend.set_delay = 5
    task = asyncio.create_task(session.set(*A))
    async with asyncio.timeout(1):
        while "set" not in backend.calls:
            await asyncio.sleep(0.01)
    task.cancel()
    with pytest.raises(asyncio.CancelledError):
        await task
    assert session.state == SessionState.UNKNOWN
    await session.close()
    assert "clear" in backend.calls


async def test_close_without_set_sends_nothing():
    backend, session = await opened()
    await session.close()
    assert "clear" not in backend.calls
    assert backend.calls[-1] == "close_tunnel"


async def test_rejected_set_keeps_previous_state():
    backend, session = await opened()
    backend.set_error = HostError("DEVICE_REJECTED", "rejected")
    with pytest.raises(HostError):
        await session.set(*A)
    assert session.state == SessionState.IDLE


async def test_rejected_set_after_disconnect_is_unknown():
    class Dies(FakeBackend):
        async def set(self, lat, lon):
            await super().set(lat, lon)
            if len(self.locations) == 2:
                self.disconnect()
                await asyncio.sleep(0.05)
                raise HostError("DEVICE_REJECTED", "拒否")

    session = DeviceSession(Dies())
    await session.open("x")
    await session.set(1, 1)
    with pytest.raises(HostError):
        await session.set(2, 2)
    assert session.state == SessionState.UNKNOWN


async def test_unresponsive_clear_times_out():
    class Stuck(FakeBackend):
        async def clear(self):
            await asyncio.Event().wait()

    session = DeviceSession(Stuck(), clear_timeout=0.05)
    await session.open("x")
    await session.set(1, 1)
    with pytest.raises(HostError) as e:
        await asyncio.wait_for(session.clear(), 2)
    assert e.value.code == "TIMEOUT"
    assert session.state == SessionState.UNKNOWN
