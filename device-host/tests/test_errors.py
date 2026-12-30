import asyncio

import pytest
from pymobiledevice3 import exceptions as pmd
from pymobiledevice3.dtx.exceptions import DTXNsError

from location_console_host.errors import HostError, to_host_error


@pytest.mark.parametrize(
    "cls,code",
    [
        (pmd.NotPairedError, "NOT_TRUSTED"),
        (pmd.NotTrustedError, "NOT_TRUSTED"),
        (pmd.PairingDialogResponsePendingError, "NOT_TRUSTED"),
        (pmd.UserDeniedPairingError, "NOT_TRUSTED"),
        (pmd.InvalidHostIDError, "NOT_TRUSTED"),
        (pmd.PasswordRequiredError, "DEVICE_LOCKED"),
        (pmd.DeveloperModeIsNotEnabledError, "DEVELOPER_MODE_OFF"),
        (pmd.UserspaceTunnelUnavailableError, "UNSUPPORTED_IOS"),
        (pmd.NoDeviceConnectedError, "DEVICE_DISCONNECTED"),
        (pmd.DeviceNotFoundError, "DEVICE_DISCONNECTED"),
        (pmd.ConnectionTerminatedError, "DEVICE_DISCONNECTED"),
        (ConnectionResetError, "DEVICE_DISCONNECTED"),
        (TimeoutError, "TIMEOUT"),
        (ValueError, "INTERNAL"),
    ],
)
def test_exception_maps_to_code(cls, code):
    assert to_host_error(cls.__new__(cls)).code == code


def test_host_error_is_returned_as_is():
    original = HostError("DEVICE_AMBIGUOUS", "x")
    assert to_host_error(original) is original


def test_message_does_not_leak_library_details():
    assert "SECRET-UDID" not in to_host_error(ValueError("SECRET-UDID")).message


def test_usbmuxd_down_is_explained():
    error = to_host_error(pmd.ConnectionFailedToUsbmuxdError())
    assert error.code == "USB_SERVICE_UNAVAILABLE"
    assert "Apple Mobile Device Service" in error.message


@pytest.mark.parametrize("exc", [asyncio.IncompleteReadError(b"", 4), pmd.BadDevError()])
def test_lost_device_is_disconnect(exc):
    assert to_host_error(exc).code == "DEVICE_DISCONNECTED"


@pytest.mark.parametrize("cls", [DTXNsError, pmd.UnrecognizedSelectorError])
def test_rejection_is_mapped(cls):
    assert to_host_error(cls.__new__(cls)).code == "DEVICE_REJECTED"
