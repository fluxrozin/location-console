"""実際の子プロセスとして、標準入出力の扱いと終了を確かめる。端末は模擬。"""

import json
import subprocess
import sys
from pathlib import Path

import pytest

FAKE = Path(__file__).with_name("fake_host.py")
SALT = "ab" * 32


@pytest.fixture
def start():
    running = []

    def run(scenario, stderr=subprocess.DEVNULL, trace=None):
        command = [sys.executable, "-I", "-X", "utf8", str(FAKE), "--scenario", scenario]
        if trace:
            command += ["--trace", str(trace)]
        process = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=stderr)
        running.append(process)
        return process

    yield run
    for process in running:
        process.kill()
        process.wait()
        for pipe in (process.stdin, process.stdout, process.stderr):
            if pipe:
                pipe.close()


def call(process, request_id, method, **params):
    process.stdin.write(json.dumps({"id": request_id, "method": method, "params": params}).encode() + b"\n")
    process.stdin.flush()
    while True:
        message = json.loads(process.stdout.readline())
        if message.get("id") == request_id:
            return message


def set_location(process):
    call(process, 1, "hello", protocol=1, salt=SALT)
    device = call(process, 2, "device.list")["result"]["devices"][0]
    session = call(process, 3, "device.open", deviceId=device["deviceId"])["result"]["sessionId"]
    return call(process, 4, "location.set", sessionId=session, latitude=1.5, longitude=2.5)


def test_eof_clears_and_exits(start, tmp_path):
    trace = tmp_path / "trace.txt"
    process = start("normal", trace=trace)
    assert set_location(process)["ok"]
    process.stdin.close()
    assert process.wait(10) == 0
    assert "clear" in trace.read_text().split()


def test_dead_parent_does_not_prevent_clearing(start, tmp_path):
    trace = tmp_path / "trace.txt"
    process = start("normal", trace=trace)
    assert set_location(process)["ok"]
    process.stdout.close()
    process.stdin.write(b'{"id":5,"method":"device.list"}\n')
    process.stdin.close()
    process.wait(10)
    assert "clear" in trace.read_text().split()


def test_stdout_is_json_only(start):
    process = start("noisy")
    assert set_location(process)["ok"]
    call(process, 9, "shutdown")
    rest = process.stdout.read().splitlines()
    assert process.wait(10) == 0
    for line in rest:
        json.loads(line)


def test_shutdown_exits_while_input_stays_open(start):
    process = start("normal")
    set_location(process)
    assert call(process, 9, "shutdown")["result"]["location"] == "clear_sent"
    assert process.wait(10) == 0


def test_real_entry_point_answers_hello():
    """端末の一覧も取得せず、接続もしない。"""
    done = subprocess.run(
        [sys.executable, "-I", "-X", "utf8", "-m", "location_console_host"],
        input=json.dumps({"id": 1, "method": "hello", "params": {"protocol": 9, "salt": SALT}}).encode() + b"\n",
        capture_output=True,
        timeout=30,
    )
    assert done.returncode == 0
    assert json.loads(done.stdout.splitlines()[0])["error"]["code"] == "BAD_REQUEST"
