"""USB で接続された端末の選択。Wi-Fi 経由の接続は常に除外する。"""

from collections.abc import Iterable
from dataclasses import dataclass

from packaging.version import Version
from pymobiledevice3 import usbmux
from pymobiledevice3.lockdown import LockdownClient, create_using_usbmux
from pymobiledevice3.usbmux import MuxDevice

from location_console_host.errors import HostError

MINIMUM_IOS = Version("17.4")


@dataclass(frozen=True)
class UsbDevice:
    udid: str


@dataclass(frozen=True)
class DeviceDescription:
    """画面に出す端末の情報。取得できない項目は None。"""

    name: str | None
    model: str | None
    ios_version: str | None


def describe_lockdown(lockdown: LockdownClient) -> DeviceDescription:
    values = lockdown.all_values
    return DeviceDescription(
        name=values.get("DeviceName"),
        model=lockdown.display_name or values.get("ProductType"),
        ios_version=values.get("ProductVersion"),
    )


async def describe(udid: str) -> DeviceDescription:
    """信頼の確認画面を出さずに、分かる範囲で調べる。"""
    lockdown = await create_using_usbmux(serial=udid, connection_type="USB", autopair=False)
    try:
        return describe_lockdown(lockdown)
    finally:
        await lockdown.close()


def usb_only(devices: Iterable[MuxDevice]) -> list[UsbDevice]:
    """USB 接続だけを残し、同じ端末の重複をまとめる。

    usbmuxd は同じ端末を USB と Wi-Fi の両方で返すことがあり、UDID のハイフンを省くこともある。
    """
    found: dict[str, UsbDevice] = {}
    for device in devices:
        if device.is_usb:
            found.setdefault(device.serial.replace("-", ""), UsbDevice(device.serial))
    return list(found.values())


async def list_usb_devices() -> list[UsbDevice]:
    return usb_only(await usbmux.list_devices())


def require_single(devices: list[UsbDevice]) -> UsbDevice:
    if not devices:
        raise HostError("DEVICE_DISCONNECTED", "USB 接続の iPhone が見つかりません。ケーブルとロック解除を確認してください。")
    if len(devices) > 1:
        raise HostError("DEVICE_AMBIGUOUS", "iPhone が複数接続されています。対象の 1 台だけを接続してください。")
    return devices[0]


def require_supported_ios(version: str) -> None:
    if Version(version) < MINIMUM_IOS:
        raise HostError(
            "UNSUPPORTED_IOS", f"iOS {version} には対応していません。iOS 17.4 以降が必要です。", retryable=False
        )
