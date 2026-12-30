"""UI に返すエラー。コードは設計書 4.3 に対応する。"""

import asyncio

from pymobiledevice3 import exceptions as pmd
from pymobiledevice3.dtx.exceptions import DTXNsError


class HostError(Exception):
    """利用者が対処できる形に整えたエラー。

    ``retryable`` は、原因を取り除けばもう一度試せるという意味で、自動再送の指示ではない。
    """

    def __init__(self, code: str, message: str, retryable: bool = True) -> None:
        super().__init__(message)
        self.code = code
        self.message = message
        self.retryable = retryable


# 上から順に判定する。PasswordRequiredError は PairingError の派生なので先に置く。
_MAPPING: tuple[tuple[tuple[type[BaseException], ...], str, str, bool], ...] = (
    (
        (pmd.PasswordRequiredError,),
        "DEVICE_LOCKED",
        "iPhone のロックを解除してから、もう一度試してください。",
        True,
    ),
    (
        (pmd.NotPairedError, pmd.NotTrustedError, pmd.PairingError, pmd.InvalidHostIDError),
        "NOT_TRUSTED",
        "iPhone がこのコンピュータを信頼していません。",
        True,
    ),
    (
        (pmd.DeveloperModeIsNotEnabledError,),
        "DEVELOPER_MODE_OFF",
        "iPhone の開発者モードが無効です。「設定 → プライバシーとセキュリティ」で有効にしてください。",
        True,
    ),
    (
        (pmd.UserspaceTunnelUnavailableError,),
        "UNSUPPORTED_IOS",
        "この iPhone には接続できません。iOS 17.4 以降が必要です。",
        False,
    ),
    (
        (DTXNsError, pmd.UnrecognizedSelectorError),
        "DEVICE_REJECTED",
        "iPhone が要求を拒否しました。",
        True,
    ),
    (
        (pmd.ConnectionFailedToUsbmuxdError,),
        "USB_SERVICE_UNAVAILABLE",
        "Apple Mobile Device Service に接続できません。Apple デバイスまたは iTunes が入っているか確認してください。",
        True,
    ),
    (
        (TimeoutError,),
        "TIMEOUT",
        "iPhone から時間内に応答がありませんでした。",
        True,
    ),
    (
        (
            pmd.NoDeviceConnectedError,
            pmd.DeviceNotFoundError,
            pmd.BadDevError,
            pmd.ConnectionTerminatedError,
            asyncio.IncompleteReadError,
            ConnectionError,
        ),
        "DEVICE_DISCONNECTED",
        "iPhone との接続が切れました。USB 接続を確認してください。",
        True,
    ),
)


def to_host_error(exc: BaseException) -> HostError:
    """例外をコードに対応付ける。元のメッセージは識別子を含み得るので、利用者には渡さない。"""
    if isinstance(exc, HostError):
        return exc
    for types, code, message, retryable in _MAPPING:
        if isinstance(exc, types):
            return HostError(code, message, retryable)
    return HostError("INTERNAL", f"予期しないエラーが発生しました（{type(exc).__name__}）。")
