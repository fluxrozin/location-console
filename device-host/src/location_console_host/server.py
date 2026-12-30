"""要求の振り分け、USB 端末の監視、セッションの寿命。"""

import asyncio
import contextlib
from collections.abc import AsyncIterator, Awaitable, Callable
from typing import Any

from location_console_host import protocol
from location_console_host.devices import DeviceDescription, UsbDevice
from location_console_host.errors import HostError, to_host_error
from location_console_host.session import Backend, DeviceSession, SessionState

DESCRIBE_TIMEOUT = 5.0
DESCRIBE_RETRY = 5.0
SHUTDOWN_TIMEOUT = 10.0

UNKNOWN_DEVICE = DeviceDescription(None, None, None)


class Server:
    """端末は同時に 1 台。端末への操作は届いた順に 1 つずつ行う。"""

    def __init__(
        self,
        send: Callable[[dict[str, Any]], None],
        list_devices: Callable[[], Awaitable[list[UsbDevice]]],
        describe: Callable[[str], Awaitable[DeviceDescription]],
        backend_factory: Callable[[], Backend],
        *,
        poll_interval: float = 1.0,
        set_timeout: float = 10.0,
        shutdown_timeout: float = SHUTDOWN_TIMEOUT,
    ) -> None:
        self._send = send
        self._list_devices = list_devices
        self._describe = describe
        self._backend_factory = backend_factory
        self._poll_interval = poll_interval
        self._set_timeout = set_timeout
        self._shutdown_timeout = shutdown_timeout

        self._salt: str | None = None
        self._tokens: dict[str, str] = {}  # UDID → deviceId。起動中は変えない
        self._present: dict[str, UsbDevice] = {}  # deviceId → 接続中の端末
        self._descriptions: dict[str, tuple[DeviceDescription, float]] = {}
        self._announced: dict[str, Any] | None = None
        self._scan_lock = asyncio.Lock()

        self._operation = asyncio.Lock()
        self._session: DeviceSession | None = None
        self._session_id: str | None = None
        self._session_token: str | None = None
        self._session_count = 0
        self._unresolved: set[str] = set()  # 位置が残っている可能性がある端末の deviceId

        self._tasks: set[asyncio.Task[None]] = set()
        self._poller: asyncio.Task[None] | None = None
        self._stopping = asyncio.Event()

    async def run(self, lines: AsyncIterator[bytes]) -> None:
        """入力が終わるか ``shutdown`` を受けるまで要求を処理し、最後に解除と切断を行う。"""
        stop = asyncio.create_task(self._stopping.wait())
        reader = asyncio.create_task(self._read(lines))
        await asyncio.wait({stop, reader}, return_when=asyncio.FIRST_COMPLETED)
        stop.cancel()
        reader.cancel()
        if not self._stopping.is_set():
            await self.shutdown()

    async def _read(self, lines: AsyncIterator[bytes]) -> None:
        async for line in lines:
            # 作った順に動き出し、操作のロックも先着順なので、要求の順序は保たれる。
            task = asyncio.create_task(self.handle(line))
            self._tasks.add(task)
            task.add_done_callback(self._tasks.discard)
        await asyncio.sleep(0)  # 最後の要求を動き出させる

    async def handle(self, line: bytes) -> None:
        request: protocol.Request | None = None
        try:
            request = protocol.parse(line)
            self._send(protocol.success(request.id, await self._dispatch(request)))
        except Exception as e:
            location = self._location_of(request.params.get("sessionId")) if request else None
            self._send(protocol.failure(request.id if request else None, to_host_error(e), location))
        if request is not None and request.method == "shutdown" and self._salt is not None:
            self._stopping.set()

    async def shutdown(self) -> str:
        """実行中の操作を打ち切り、解除を試みて閉じる。位置の状態を返す。"""
        current = asyncio.current_task()
        others = [t for t in (*self._tasks, self._poller) if t is not None and t is not current]
        for task in others:
            task.cancel()
        session = self._session

        async def finish() -> None:
            await asyncio.gather(*others, return_exceptions=True)
            if session is not None:
                await session.close()

        # 打ち切った後の後片付けまで待つと上限を超えるので、完了を待たずに戻る。
        closing = asyncio.create_task(finish())
        await asyncio.wait({closing}, timeout=self._shutdown_timeout)
        closing.cancel()
        if session is None:
            return SessionState.UNKNOWN if self._unresolved else SessionState.IDLE
        return SessionState.UNKNOWN if session.state == SessionState.SET else session.state

    async def _dispatch(self, request: protocol.Request) -> dict[str, Any]:
        params = request.params
        if request.method == "hello":
            return self._hello(params)
        if self._salt is None:
            raise protocol.bad_request("最初に hello が必要です。")
        match request.method:
            case "device.list":
                devices, error = await self._scan()
                if error is not None:
                    raise error
                return {"devices": devices}
            case "device.open":
                token, pair = protocol.text(params, "deviceId"), params.get("pair", False)
                if not isinstance(pair, bool):
                    raise protocol.bad_request("pair が正しくありません。")
                async with self._operation:
                    return await self._open(token, pair)
            case "location.set":
                async with self._operation:
                    session = self._require_session(params)
                    await session.set(*protocol.coordinate(params))
                    return {"sessionId": self._session_id, "status": "set_acknowledged"}
            case "location.clear":
                async with self._operation:
                    await self._require_session(params).clear()
                    return {"sessionId": self._session_id, "status": "clear_sent"}
            case "device.close":
                async with self._operation:
                    self._require_session(params)
                    return {"status": "closed", "location": await self._close_session()}
            case "shutdown":
                return {"status": "closed", "location": await self.shutdown()}
        raise protocol.bad_request("対応していない要求です。")

    def _hello(self, params: dict[str, Any]) -> dict[str, Any]:
        if params.get("protocol") != protocol.PROTOCOL:
            raise protocol.bad_request("プロトコルの版が一致しません。")
        self._salt = protocol.salt(params)
        if self._poller is None:
            self._poller = asyncio.create_task(self._poll())
        return {"protocol": protocol.PROTOCOL, "host": "location-console-host"}

    # --- セッション ---

    async def _open(self, token: str, pair: bool) -> dict[str, Any]:
        await self._close_session()
        device = self._present.get(token)
        if device is None:
            raise HostError("DEVICE_DISCONNECTED", "選んだ iPhone が見つかりません。USB 接続を確認してください。")
        state = SessionState.UNKNOWN if token in self._unresolved else SessionState.IDLE
        session = DeviceSession(self._backend_factory(), set_timeout=self._set_timeout, state=state)
        info = await session.open(device.udid, pair)

        self._session_count += 1
        session_id = f"s{self._session_count}"
        self._session, self._session_id, self._session_token = session, session_id, token
        session.on_lost = lambda: self._lost(session_id, token, session)
        old = self._descriptions.get(token, (UNKNOWN_DEVICE, 0))[0]
        self._descriptions[token] = (
            DeviceDescription(info.name or old.name, info.model or old.model or info.product_type, info.ios_version),
            0,
        )
        return {"sessionId": session_id, "device": self._device(token, device)}

    async def _close_session(self) -> str:
        session, token = self._session, self._session_token
        if session is None or token is None:
            return SessionState.IDLE
        await session.close()
        self._remember(token, session)
        self._session = self._session_id = self._session_token = None
        return SessionState.UNKNOWN if session.state == SessionState.SET else session.state

    def _lost(self, session_id: str, token: str, session: DeviceSession) -> None:
        self._remember(token, session)
        self._send({"event": "device.disconnected", "sessionId": session_id, "location": session.state})
        # 監視の間隔より短い抜き差しでは一覧が変わらない。次の監視で、もう一度知らせる。
        self._announced = None

    def _remember(self, token: str, session: DeviceSession) -> None:
        if session.state in (SessionState.SET, SessionState.UNKNOWN):
            self._unresolved.add(token)
        else:
            self._unresolved.discard(token)

    def _require_session(self, params: dict[str, Any]) -> DeviceSession:
        if self._session is None or protocol.text(params, "sessionId") != self._session_id:
            raise HostError("STALE_SESSION", "接続が切り替わりました。もう一度操作してください。")
        return self._session

    def _location_of(self, session_id: Any) -> str | None:
        return self._session.state if self._session is not None and session_id == self._session_id else None

    # --- 端末の監視 ---

    async def _poll(self) -> None:
        while True:
            devices, error = await self._scan()
            event: dict[str, Any] = {"event": "device.listChanged", "devices": devices}
            if error is not None:
                event["error"] = protocol.error_body(error)
            if event != self._announced:
                self._announced = event
                self._send(event)
            await asyncio.sleep(self._poll_interval)

    async def _scan(self) -> tuple[list[dict[str, Any]], HostError | None]:
        async with self._scan_lock:
            try:
                async with asyncio.timeout(DESCRIBE_TIMEOUT):
                    found = await self._list_devices()
            except Exception as e:
                self._present = {}
                return [], to_host_error(e)
            present = {self._token(d.udid): d for d in found}
            for token in self._descriptions.keys() - present.keys():
                del self._descriptions[token]
            self._present = present
            for token, device in present.items():
                await self._refresh(token, device.udid)
            return [self._device(token, device) for token, device in present.items()], None

    async def _refresh(self, token: str, udid: str) -> None:
        """名前などを、現れたときに一度だけ調べる。ロック中などで取れなければ、少し置いて調べ直す。"""
        now = asyncio.get_running_loop().time()
        known, retry_at = self._descriptions.get(token, (UNKNOWN_DEVICE, 0.0))
        if None not in (known.name, known.model, known.ios_version) or now < retry_at:
            return
        description = known
        with contextlib.suppress(Exception):
            async with asyncio.timeout(DESCRIBE_TIMEOUT):
                description = await self._describe(udid)
        self._descriptions[token] = (description, now + DESCRIBE_RETRY)

    def _token(self, udid: str) -> str:
        return self._tokens.setdefault(udid.replace("-", ""), f"d{len(self._tokens) + 1}")

    def _device(self, token: str, device: UsbDevice) -> dict[str, Any]:
        description = self._descriptions.get(token, (UNKNOWN_DEVICE, 0))[0]
        return {
            "deviceId": token,
            "fingerprint": protocol.fingerprint(self._salt or "", device.udid),
            "name": description.name,
            "model": description.model,
            "iosVersion": description.ios_version,
        }
