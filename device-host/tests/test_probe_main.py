import asyncio
import subprocess
import sys

import pytest

from fakes import FakeBackend
from location_console_host import probe
from location_console_host.devices import UsbDevice

NOTICE = "recover を実行してください"
A = ["--a", "35.681236", "139.767125"]


@pytest.fixture
def start(monkeypatch):
    async def go(argv, backend, answer="y"):
        async def devices():
            return [UsbDevice("00008120-000000000000000A")]

        async def ask(_prompt):
            return answer

        monkeypatch.setattr(probe, "list_usb_devices", devices)
        monkeypatch.setattr(probe, "PmdBackend", lambda: backend)
        monkeypatch.setattr(probe, "ask_console", ask)
        return await probe.main(probe.parse_args(argv))

    return go


async def test_timed_out_set_tells_user_to_recover(start, capsys):
    backend = FakeBackend()
    backend.set_error = TimeoutError()
    assert await start(["clear-only", *A], backend) == 1
    assert NOTICE in capsys.readouterr().err


async def test_failed_clear_tells_user_to_recover(start, capsys):
    backend = FakeBackend()
    backend.clear_error = ConnectionResetError()
    assert await start(["clear-only", *A], backend) == 1
    assert NOTICE in capsys.readouterr().err


async def test_failed_recover_says_location_may_remain(start, capsys):
    backend = FakeBackend()
    backend.open_dvt_error = ConnectionResetError()
    assert await start(["recover"], backend) == 1
    assert NOTICE in capsys.readouterr().err


async def test_clean_run_has_no_notice(start, capsys):
    assert await start(["clear-only", *A], FakeBackend()) == 0
    assert NOTICE not in capsys.readouterr().err


async def test_unresponsive_device_list_times_out(monkeypatch, capsys):
    async def never():
        await asyncio.Event().wait()

    monkeypatch.setattr(probe, "list_usb_devices", never)
    monkeypatch.setattr(probe, "OPEN_TIMEOUT", 0.05)
    code = await asyncio.wait_for(probe.main(probe.parse_args(["info"])), 2)
    assert code == 1
    assert "TIMEOUT" in capsys.readouterr().err


async def test_type_ahead_is_discarded(monkeypatch):
    typed = list("y\ry\r")

    class Console:
        kbhit = staticmethod(lambda: bool(typed))
        getwch = staticmethod(lambda: typed.pop(0))

    left_at_prompt = []

    def fake_input(_prompt):
        left_at_prompt.append("".join(typed))
        return ""

    monkeypatch.setattr(probe, "msvcrt", Console, raising=False)
    monkeypatch.setattr("builtins.input", fake_input)
    assert await probe.ask_console("送りますか: ") == ""
    assert left_at_prompt == [""]


# 実際のプロセスに割り込みを送り、Windows の select() 待ちでも反応するかを見る。
SCRIPT = """
import _thread, asyncio, signal, sys, threading, time
sys.path.insert(0, "tests")
from fakes import FakeBackend
from location_console_host import probe
from location_console_host.devices import UsbDevice

mode = sys.argv[1]
interrupts = 1 if mode == "stuck" else 2

async def stuck():
    await asyncio.Event().wait()

async def devices():
    if mode == "stuck":
        await stuck()
    return [UsbDevice("x")]

class SlowClear(FakeBackend):
    async def clear(self):
        await asyncio.sleep(3)

async def ask(_):
    return "y"

def press():
    for _ in range(interrupts):
        time.sleep(1)
        signal.raise_signal(signal.SIGINT)

probe.list_usb_devices = devices
probe.PmdBackend = SlowClear
probe.ask_console = ask
sys.argv = ["probe", "info"] if mode == "stuck" else ["probe", "hold", "--a", "1", "1", "--b", "2", "2"]
threading.Thread(target=press, daemon=True).start()
probe.cli()
"""


def interrupt(mode):
    return subprocess.run(
        [sys.executable, "-X", "utf8", "-c", SCRIPT, mode], capture_output=True, encoding="utf-8", timeout=8
    )


def test_ctrl_c_works_while_device_list_is_stuck():
    done = interrupt("stuck")
    assert done.returncode == 130
    assert "Traceback" not in done.stderr


def test_second_ctrl_c_ends_with_the_notice():
    done = interrupt("hold")
    assert done.returncode == 130
    assert "解除しています" in done.stdout
    assert NOTICE in done.stderr.strip().splitlines()[-1]
