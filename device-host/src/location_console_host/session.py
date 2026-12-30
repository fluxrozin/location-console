"""1 台の端末との接続と、位置の設定状態を管理する。"""

import asyncio
import contextlib
from collections.abc import Awaitable, Callable
from dataclasses import dataclass
from enum import StrEnum
from typing import Protocol

from pymobiledevice3.exceptions import DeveloperModeIsNotEnabledError, NotPairedError
from pymobiledevice3.lockdown import LockdownClient, create_using_usbmux
from pymobiledevice3.remote.tunnel_service import CoreDeviceTunnelProxy
from pymobiledevice3.remote.userspace_tunnel import TunnelProvider, UserspaceRsdTunnel
from pymobiledevice3.services.dvt.instruments.dvt_provider import DvtProvider
from pymobiledevice3.services.dvt.instruments.location_simulation import LocationSimulation

from location_console_host.devices import describe_lockdown, require_supported_ios
from location_console_host.errors import HostError, to_host_error

OPEN_TIMEOUT = 30.0
PAIR_TIMEOUT = 90.0
RELEASE_TIMEOUT = 2.0


@dataclass(frozen=True)
class DeviceInfo:
    product_type: str
    ios_version: str
    developer_mode: bool
    name: str | None = None
    model: str | None = None


class SessionState(StrEnum):
    IDLE = "idle"
    SET = "set"
    CLEAR_SENT = "clear_sent"
    UNKNOWN = "unknown"


class Backend(Protocol):
    async def read_info(self, udid: str, pair: bool) -> DeviceInfo: ...
    async def open_tunnel(self, udid: str, pair: bool) -> DeviceInfo: ...
    async def open_dvt(self) -> None: ...
    async def set(self, lat: float, lon: float) -> None: ...
    async def clear(self) -> None: ...
    async def close_dvt(self) -> None: ...
    async def close_tunnel(self) -> None: ...
    async def wait_disconnected(self) -> None: ...


class DeviceSession:
    """操作を直列化し、端末に位置が残っている可能性を ``state`` に正しく反映する。

    ``CLEAR_SENT`` は解除要求を送れたことだけを表す。端末は解除に応答を返さない。
    """

    def __init__(
        self,
        backend: Backend,
        *,
        set_timeout: float = 10,
        clear_timeout: float = 5,
        state: SessionState = SessionState.IDLE,
    ) -> None:
        self.state = state
        self.on_lost: Callable[[], None] | None = None  # 閉じる操作以外で接続を失ったとき、一度だけ呼ぶ
        self._backend = backend
        self._set_timeout = set_timeout
        self._clear_timeout = clear_timeout
        self._lock = asyncio.Lock()
        self._connected = False
        self._dvt_open = False
        self._watcher: asyncio.Task[None] | None = None

    async def open(self, udid: str, pair: bool = False) -> DeviceInfo:
        async with self._lock:
            try:
                async with asyncio.timeout(PAIR_TIMEOUT if pair else OPEN_TIMEOUT):
                    info = await self._backend.open_tunnel(udid, pair)
                    await self._backend.open_dvt()
            except BaseException as e:
                await self._release()
                if isinstance(e, Exception):
                    raise to_host_error(e) from e
                raise
            self._connected = self._dvt_open = True
            self._watcher = asyncio.create_task(self._watch_disconnect())
            return info

    async def set(self, lat: float, lon: float) -> None:
        async with self._lock:
            self._require_connected()
            previous = self.state
            try:
                async with asyncio.timeout(self._set_timeout):
                    await self._ensure_dvt()
                    self.state = SessionState.UNKNOWN
                    await self._backend.set(lat, lon)
            except Exception as e:
                error = to_host_error(e)
                if error.code == "DEVICE_REJECTED":
                    lost = previous == SessionState.SET and not self._connected
                    self.state = SessionState.UNKNOWN if lost else previous
                elif error.code == "TIMEOUT":
                    # 遅れた要求が後から効かないよう、接続ごと捨てる。
                    lost = self._connected
                    await self._release()
                    if lost:
                        self._notify_lost()
                raise error from e
            self.state = SessionState.SET if self._connected else SessionState.UNKNOWN

    async def clear(self, close_dvt: bool = True) -> None:
        async with self._lock:
            self._require_connected()
            await self._clear_locked(close_dvt)

    async def drop_dvt(self) -> None:
        """解除を送らずに DVT だけを閉じる。M0 で端末の挙動を測るための操作。"""
        async with self._lock:
            self._require_connected()
            self.state = SessionState.UNKNOWN
            await self._close_dvt()

    async def close(self) -> None:
        """位置が残っている可能性があれば解除を試み、接続を閉じる。結果は ``state`` に残る。"""
        async with self._lock:
            try:
                if self._connected and self.state in (SessionState.SET, SessionState.UNKNOWN):
                    with contextlib.suppress(HostError):
                        await self._clear_locked(close_dvt=True)
            finally:
                await self._release()

    async def _clear_locked(self, close_dvt: bool) -> None:
        self.state = SessionState.UNKNOWN
        try:
            async with asyncio.timeout(self._clear_timeout):
                await self._ensure_dvt()
                await self._backend.clear()
                if close_dvt:
                    await self._close_dvt()
        except Exception as e:
            # 応答しない経路を使い続けないよう閉じる。再試行では新しい経路を開く。
            await _quietly(self._close_dvt())
            raise to_host_error(e) from e
        self.state = SessionState.CLEAR_SENT

    async def _ensure_dvt(self) -> None:
        if not self._dvt_open:
            await self._backend.open_dvt()
            self._dvt_open = True

    async def _close_dvt(self) -> None:
        self._dvt_open = False
        await self._backend.close_dvt()

    def _require_connected(self) -> None:
        if not self._connected:
            raise HostError("DEVICE_DISCONNECTED", "iPhone に接続していません。USB 接続を確認してください。")

    async def _watch_disconnect(self) -> None:
        await self._backend.wait_disconnected()
        self._connected = False
        if self.state == SessionState.SET:
            self.state = SessionState.UNKNOWN
        self._notify_lost()

    def _notify_lost(self) -> None:
        if self.on_lost is not None:
            self.on_lost()

    async def _release(self) -> None:
        self._connected = self._dvt_open = False
        if self._watcher is not None:
            self._watcher.cancel()
            self._watcher = None
        for step in (self._backend.close_dvt, self._backend.close_tunnel):
            await _quietly(step())


async def _quietly(step: Awaitable[None]) -> None:
    """後片付けの失敗で、本来の結果を隠さない。"""
    with contextlib.suppress(Exception):
        async with asyncio.timeout(RELEASE_TIMEOUT):
            await step


class PmdBackend:
    """pymobiledevice3 による実装。USB 以外の経路は使わない。

    PreferredRsdTunnel は Wi-Fi 経由の探索に切り替わることがあるので、USB の lockdown から
    自分でトンネルを組み立てる。
    """

    def __init__(self) -> None:
        self._tunnel: UserspaceRsdTunnel | None = None
        self._dvt: DvtProvider | None = None
        self._location: LocationSimulation | None = None
        self._dvt_lost = False
        self._dvt_watcher: asyncio.Task[None] | None = None

    async def read_info(self, udid: str, pair: bool) -> DeviceInfo:
        lockdown = await self._connect_lockdown(udid, pair)
        try:
            return await _device_info(lockdown)
        finally:
            await lockdown.close()

    async def open_tunnel(self, udid: str, pair: bool) -> DeviceInfo:
        lockdown = await self._connect_lockdown(udid, pair)

        async def provider() -> TunnelProvider:
            return TunnelProvider(await CoreDeviceTunnelProxy.create(lockdown), lockdown)

        try:
            require_supported_ios(lockdown.product_version)
            info = await _device_info(lockdown)
            if not info.developer_mode:
                raise to_host_error(DeveloperModeIsNotEnabledError())
            tunnel = UserspaceRsdTunnel(provider_factory=provider)
            await tunnel.aopen()
        except BaseException:
            await lockdown.close()
            raise
        self._tunnel = tunnel  # 以後、lockdown はトンネルが閉じる
        return info

    async def open_dvt(self) -> None:
        if self._tunnel is None or self._tunnel.rsd is None:
            raise ConnectionResetError
        dvt = DvtProvider(self._tunnel.rsd)
        try:
            await dvt.connect()
            location = LocationSimulation(dvt)
            await location.connect()
        except BaseException:
            await dvt.close()
            raise
        self._dvt, self._location = dvt, location
        self._dvt_watcher = asyncio.create_task(self._watch_dvt(dvt))

    async def set(self, lat: float, lon: float) -> None:
        await self._require_location().set(lat, lon)

    async def clear(self) -> None:
        await self._require_location().clear()

    async def close_dvt(self) -> None:
        if self._dvt_watcher is not None:
            self._dvt_watcher.cancel()
            self._dvt_watcher = None
        dvt, self._dvt, self._location = self._dvt, None, None
        if dvt is not None:
            await dvt.close()

    async def close_tunnel(self) -> None:
        tunnel, self._tunnel = self._tunnel, None
        if tunnel is not None:
            await tunnel.aclose()

    async def wait_disconnected(self) -> None:
        while not self._dvt_lost and self._tunnel is not None and self._tunnel.rsd is not None:
            await asyncio.sleep(0.5)

    async def _connect_lockdown(self, udid: str, pair: bool) -> LockdownClient:
        lockdown = await create_using_usbmux(
            serial=udid,
            connection_type="USB",
            autopair=pair,
            pair_timeout=PAIR_TIMEOUT - 10 if pair else None,
        )
        if not lockdown.paired:
            await lockdown.close()
            raise to_host_error(NotPairedError())
        return lockdown

    async def _watch_dvt(self, dvt: DvtProvider) -> None:
        await dvt.dtx.wait_disconnected()
        self._dvt_lost = True

    def _require_location(self) -> LocationSimulation:
        if self._location is None:
            raise ConnectionResetError
        return self._location


async def _device_info(lockdown: LockdownClient) -> DeviceInfo:
    description = describe_lockdown(lockdown)
    return DeviceInfo(
        product_type=lockdown.product_type or "不明",
        ios_version=lockdown.product_version,
        developer_mode=await lockdown.get_developer_mode_status(),
        name=description.name,
        model=description.model,
    )
