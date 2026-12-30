"""M0 用の対話プローブ。実機での挙動を 1 項目ずつ確かめる。

位置を送る直前に毎回確認し、中断や失敗のときも解除を試みる（kill だけは例外）。
"""

import argparse
import asyncio
import json
import math
import msvcrt
import os
import sys
import threading
import time
from collections.abc import Awaitable, Callable
from typing import Any, NoReturn

from location_console_host.devices import list_usb_devices, require_single
from location_console_host.errors import HostError, to_host_error
from location_console_host.session import (
    OPEN_TIMEOUT,
    PAIR_TIMEOUT,
    DeviceInfo,
    DeviceSession,
    PmdBackend,
    SessionState,
)

Point = tuple[float, float]
Ask = Callable[[str], Awaitable[str]]

NEEDS_A = {"hold", "clear-only", "close-only", "unplug", "kill"}
NEEDS_B = {"hold"}
UNPLUG_WAIT = 60
NEVER_SENDS = {"info", "connect"}
RECOVERY_NOTICE = (
    "位置が残っている可能性があります。ケーブルを確認し、recover を実行してください。"
    "戻らないときは docs/verification/m0.md の復旧手順を参照してください。"
)


class Aborted(Exception):
    """利用者が送信を断った。"""


async def run(
    command: str,
    session: DeviceSession,
    udid: str,
    ask: Ask,
    a: Point | None,
    b: Point | None,
    hold_seconds: float,
    say: Callable[[str], None] = print,
    exit_process: Callable[[int], Any] = os._exit,
) -> dict[str, Any]:
    started = time.monotonic()
    observations: dict[str, str] = {}
    result: dict[str, Any] = {
        "command": command,
        "result": "done",
        "error": None,
        "product_type": None,
        "ios": None,
        "observations": observations,
    }

    def finish() -> dict[str, Any]:
        return result | {"state": str(session.state), "seconds": round(time.monotonic() - started, 1)}

    async def send(name: str, point: Point | None) -> None:
        assert point is not None
        prompt = f"{info.product_type}（iOS {info.ios_version}）へ地点 {name} {point[0]}, {point[1]} を送ります。よければ y: "
        if (await ask(prompt)).strip().lower() != "y":
            raise Aborted
        await session.set(*point)
        say(f"地点 {name} の設定要求が成功しました。")

    async def observe(key: str, question: str) -> None:
        answer = (await ask(f"{question} [y=はい / n=いいえ / ?=分からない]: ")).strip().lower()
        observations[key] = answer if answer in ("y", "n") else "?"

    async def observe_return(key: str) -> None:
        await observe(key, "iPhone の地図は、実際の現在地に戻りましたか")

    try:
        info = await session.open(udid)
        result |= {"product_type": info.product_type, "ios": info.ios_version}
        say(f"接続しました: {info.product_type}（iOS {info.ios_version}）")

        if command in NEEDS_A:
            await send("A", a)
            if command != "hold":
                await observe("a_applied", "iPhone の地図に地点 A が反映されましたか")

        match command:
            case "connect":
                pass
            case "recover":
                await session.clear()
                say("解除要求を送信しました。")
                await observe_return("returned")
            case "hold":
                await _hold(session, hold_seconds, say)
                await observe("a_held", "地点 A が反映され、待っている間も維持されましたか")
                await send("B", b)
                await observe("b_applied", "iPhone の地図は地点 B に変わりましたか")
                await session.clear()
                say("解除要求を送信しました。")
                await observe_return("returned")
            case "clear-only":
                await session.clear(close_dvt=False)
                say("解除要求を送信しました。接続は開いたままです。")
                await observe_return("returned_with_dvt_open")
                await session.close()
                say("接続を閉じました。")
                await observe_return("returned_after_close")
            case "close-only":
                await session.drop_dvt()
                say("解除を送らずに、位置情報の接続だけを閉じました。")
                await observe_return("returned_without_clear")
                await session.clear()
                say("解除要求を送信しました。")
                await observe_return("returned")
            case "unplug":
                say(f"USB ケーブルを抜いてください（{UNPLUG_WAIT} 秒以内）。")
                await _wait_for_loss(session)
                say("切断を検知しました。状態は不明です。")
                await observe_return("returned_after_unplug")
            case "kill":
                say("解除せずにプロセスを強制終了します。iPhone の地図を確認し、続けて recover を実行してください。")
                say(json.dumps(finish(), ensure_ascii=False))
                exit_process(1)
    except Aborted:
        result["result"] = "aborted"
    except Exception as e:
        error = to_host_error(e)
        result |= {"result": "error", "error": error.code}
        say(error.message)
    except asyncio.CancelledError:
        say("中断しました。解除しています。そのままお待ちください。")
        raise
    finally:
        await session.close()
    return finish()


async def _hold(session: DeviceSession, seconds: float, say: Callable[[str], None]) -> None:
    say(f"{seconds:g} 秒間、接続を維持します。")
    end = time.monotonic() + seconds
    next_report = time.monotonic() + 60
    while (left := end - time.monotonic()) > 0:
        _require_set(session)
        if time.monotonic() >= next_report:
            say(f"残り {left:.0f} 秒")
            next_report += 60
        await asyncio.sleep(min(left, 0.5))
    _require_set(session)


def _require_set(session: DeviceSession) -> None:
    if session.state != SessionState.SET:
        raise HostError("DEVICE_DISCONNECTED", "維持している間に接続が切れました。")


async def _wait_for_loss(session: DeviceSession) -> None:
    async with asyncio.timeout(UNPLUG_WAIT):
        while session.state == SessionState.SET:
            await asyncio.sleep(0.2)


async def ask_console(prompt: str) -> str:
    """イベントループを止めずに入力を待つ。ループが止まるとトンネルも止まり、位置が維持できない。

    中断時に終了を妨げないよう、デーモンスレッドで読む。
    """
    loop = asyncio.get_running_loop()
    answer: asyncio.Future[str] = loop.create_future()

    def deliver(text: str) -> None:
        if not answer.done():
            answer.set_result(text)

    def read() -> None:
        try:
            # 待ち時間中に押されたキーを、読んでいない確認への答えにしない。
            while msvcrt.kbhit():
                msvcrt.getwch()
            text = input(prompt)
        except (EOFError, KeyboardInterrupt):
            text = ""
        try:
            loop.call_soon_threadsafe(deliver, text)
        except RuntimeError:
            pass  # 待っている間にループが終わった

    threading.Thread(target=read, daemon=True).start()
    return await answer


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(prog="probe", description="Location Console M0 の実機検証")
    parser.add_argument(
        "command", choices=["info", "connect", "hold", "clear-only", "close-only", "unplug", "kill", "recover"]
    )
    parser.add_argument("--a", nargs=2, type=float, metavar=("LAT", "LON"), help="地点 A（緯度 経度）")
    parser.add_argument("--b", nargs=2, type=float, metavar=("LAT", "LON"), help="地点 B（緯度 経度）")
    parser.add_argument("--hold-seconds", type=float, default=600, help="維持する秒数（既定 600）")
    parser.add_argument("--pair", action="store_true", help="info のとき、iPhone に信頼の確認を表示する")
    args = parser.parse_args(argv)
    for name, commands in (("a", NEEDS_A), ("b", NEEDS_B)):
        point = getattr(args, name)
        if point is None:
            if args.command in commands:
                parser.error(f"{args.command} には --{name} 緯度 経度 が必要です")
            continue
        lat, lon = point
        if not (math.isfinite(lat) and math.isfinite(lon) and abs(lat) <= 90 and abs(lon) <= 180):
            parser.error(f"--{name} の座標が範囲外です（緯度 経度の順で指定）")
        setattr(args, name, (lat, lon))
    if args.pair and args.command != "info":
        parser.error("--pair は info でだけ使えます")
    return args


def _describe(info: DeviceInfo) -> str:
    mode = "有効" if info.developer_mode else "無効"
    return f"機種: {info.product_type}\niOS: {info.ios_version}\n開発者モード: {mode}"


async def _wake_loop() -> None:
    """Windows の select() は Ctrl+C で起きないため、定期的にループを回す。"""
    while True:
        await asyncio.sleep(0.5)


async def main(args: argparse.Namespace) -> int:
    waker = asyncio.create_task(_wake_loop())
    try:
        return await _main(args)
    finally:
        waker.cancel()


async def _main(args: argparse.Namespace) -> int:
    try:
        async with asyncio.timeout(OPEN_TIMEOUT):
            device = require_single(await list_usb_devices())
        if args.command == "info":
            if args.pair:
                print("iPhone に確認が出たら「信頼」を選び、パスコードを入力してください。")
            async with asyncio.timeout(PAIR_TIMEOUT if args.pair else OPEN_TIMEOUT):
                print(_describe(await PmdBackend().read_info(device.udid, args.pair)))
            return 0
    except Exception as e:
        error = to_host_error(e)
        print(f"{error.code}: {error.message}", file=sys.stderr)
        _warn_if_location_may_remain(args.command, done=False, state=None)
        return 1

    session = DeviceSession(PmdBackend())
    try:
        result = await run(args.command, session, device.udid, ask_console, args.a, args.b, args.hold_seconds)
    except asyncio.CancelledError:
        print(f"中断しました。状態: {session.state}", file=sys.stderr)
        _warn_if_location_may_remain(args.command, done=False, state=session.state)
        return 130
    print(json.dumps(result, ensure_ascii=False))
    done = result["result"] == "done"
    _warn_if_location_may_remain(args.command, done, session.state)
    return 0 if done else 1


def _warn_if_location_may_remain(command: str, done: bool, state: SessionState | None) -> None:
    # recover が解除を送れずに終わったなら、前回の位置が残っているかもしれない。
    if state == SessionState.UNKNOWN or (command == "recover" and not done and state != SessionState.CLEAR_SENT):
        print(RECOVERY_NOTICE, file=sys.stderr)


def cli() -> NoReturn:
    args = parse_args()
    try:
        # Windows の既定ループは pymobiledevice3 の一部の通信に対応しない。
        code = asyncio.run(main(args), loop_factory=asyncio.SelectorEventLoop)
    except KeyboardInterrupt:
        # 接続前の中断か、解除を待つ間の 2 回目の Ctrl+C。
        print("中断しました。", file=sys.stderr)
        if args.command not in NEVER_SENDS:
            print(RECOVERY_NOTICE, file=sys.stderr)
        code = 130
    sys.stdout.flush()
    sys.stderr.flush()
    # 入力待ちのスレッドが標準入力を握ったままでも、確実に終了する。
    os._exit(code)


if __name__ == "__main__":
    cli()
