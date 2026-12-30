import asyncio
import json

import pytest

from fakes import FakeBackend
from location_console_host.probe import parse_args, run
from location_console_host.session import DeviceSession

A = (35.681236, 139.767125)
B = (-33.8568, 151.2153)
UDID = "00008120-000000000000000A"


async def probe(command, answers, backend=None, **options):
    backend = backend or FakeBackend()
    replies = iter(answers)

    async def ask(_prompt):
        return next(replies)

    options.setdefault("say", lambda _text: None)
    result = await run(command, DeviceSession(backend), UDID, ask, A, B, hold_seconds=0, **options)
    return backend, result


async def test_declining_sends_nothing():
    backend, result = await probe("hold", [""])
    assert backend.locations == []
    assert "clear" not in backend.calls
    assert result["result"] == "aborted"


async def test_hold_order():
    backend, result = await probe("hold", ["y"] * 9)
    assert [c for c in backend.calls if c in ("set", "clear")] == ["set", "set", "clear"]
    assert backend.locations == [A, B]
    assert result["result"] == "done"
    assert result["state"] == "clear_sent"


async def test_declining_b_still_clears_a():
    backend, result = await probe("hold", ["y", "y", ""])
    assert backend.locations == [A]
    assert "clear" in backend.calls
    assert result["result"] == "aborted"


async def test_interrupt_during_hold_clears():
    backend = FakeBackend()

    async def ask(_prompt):
        return "y"

    task = asyncio.create_task(
        run("hold", DeviceSession(backend), UDID, ask, A, B, hold_seconds=60, say=lambda _t: None)
    )
    async with asyncio.timeout(1):
        while "set" not in backend.calls:
            await asyncio.sleep(0.01)
    await asyncio.sleep(0.05)
    task.cancel()
    with pytest.raises(asyncio.CancelledError):
        await task
    assert backend.locations == [A]
    assert "clear" in backend.calls


async def test_error_during_b_clears():
    class FailsOnB(FakeBackend):
        async def set(self, lat, lon):
            await super().set(lat, lon)
            if (lat, lon) == B:
                raise ConnectionResetError

    backend, result = await probe("hold", ["y"] * 9, FailsOnB())
    assert "clear" in backend.calls
    assert result["error"] == "DEVICE_DISCONNECTED"


async def test_disconnect_during_hold_ends_early():
    backend = FakeBackend()

    async def ask(_prompt):
        return "y"

    task = asyncio.create_task(
        run("hold", DeviceSession(backend), UDID, ask, A, B, hold_seconds=60, say=lambda _t: None)
    )
    async with asyncio.timeout(1):
        while "set" not in backend.calls:
            await asyncio.sleep(0.01)
    await asyncio.sleep(0.05)
    backend.disconnect()
    result = await asyncio.wait_for(task, 3)
    assert backend.locations == [A]
    assert result["error"] == "DEVICE_DISCONNECTED"
    assert result["state"] == "unknown"


async def test_result_has_no_private_data():
    _, result = await probe("hold", ["y"] * 9)
    text = json.dumps(result)
    assert UDID not in text
    for value in (*A, *B):
        assert str(value) not in text


async def test_connect_sends_nothing():
    backend, result = await probe("connect", [])
    assert "set" not in backend.calls and "clear" not in backend.calls
    assert result["state"] == "idle"


async def test_recover_sends_only_clear():
    backend, result = await probe("recover", ["y"])
    assert "clear" in backend.calls
    assert backend.locations == []
    assert result["state"] == "clear_sent"


async def test_clear_only_observes_before_closing_dvt():
    backend = FakeBackend()
    seen = []

    async def ask(prompt):
        seen.append((prompt, list(backend.calls)))
        return "y"

    await run("clear-only", DeviceSession(backend), UDID, ask, A, None, hold_seconds=0, say=lambda _t: None)
    after_clear = next(calls for _, calls in seen if "clear" in calls)
    assert "close_dvt" not in after_clear


async def test_close_only_observes_before_clear():
    backend = FakeBackend()
    seen = []

    async def ask(_prompt):
        seen.append(list(backend.calls))
        return "y"

    await run("close-only", DeviceSession(backend), UDID, ask, A, None, hold_seconds=0, say=lambda _t: None)
    after_close = next(calls for calls in seen if "close_dvt" in calls)
    assert "clear" not in after_close
    assert "clear" in backend.calls


async def test_kill_exits_without_clear():
    class Exited(BaseException):
        pass

    backend = FakeBackend()

    def exit_process(_code):
        backend.calls.append("exit")
        raise Exited

    with pytest.raises(Exited):
        await probe("kill", ["y"] * 9, backend, exit_process=exit_process)
    assert "clear" not in backend.calls[: backend.calls.index("exit")]


@pytest.mark.parametrize(
    "argv",
    [
        ["hold"],
        ["hold", "--a", "35", "139"],
        ["clear-only"],
        ["clear-only", "--a", "139.7", "35.6"],
        ["clear-only", "--a", "nan", "0"],
    ],
)
def test_missing_or_invalid_coordinates_are_refused(argv):
    with pytest.raises(SystemExit):
        parse_args(argv)


def test_negative_coordinates_are_accepted():
    assert parse_args(["clear-only", "--a", "-33.8568", "-70.5"]).a == (-33.8568, -70.5)
