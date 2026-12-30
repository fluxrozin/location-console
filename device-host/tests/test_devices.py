from types import SimpleNamespace

import pytest

from location_console_host.devices import UsbDevice, require_single, require_supported_ios, usb_only
from location_console_host.errors import HostError


def mux(serial, kind):
    return SimpleNamespace(serial=serial, connection_type=kind, is_usb=kind == "USB")


def test_same_phone_on_usb_and_wifi_counts_once():
    assert usb_only([mux("A-1", "Network"), mux("A-1", "USB")]) == [UsbDevice("A-1")]


def test_wifi_only_phone_is_ignored():
    assert usb_only([mux("A-1", "Network")]) == []


def test_udid_with_and_without_dash_is_one_device():
    assert len(usb_only([mux("A-1", "USB"), mux("A1", "USB")])) == 1


@pytest.mark.parametrize("count,code", [(0, "DEVICE_DISCONNECTED"), (2, "DEVICE_AMBIGUOUS")])
def test_requires_exactly_one_device(count, code):
    with pytest.raises(HostError) as e:
        require_single([UsbDevice(str(i)) for i in range(count)])
    assert e.value.code == code


@pytest.mark.parametrize("version", ["17.4", "17.10", "18.0", "27.2"])
def test_supported_ios(version):
    require_supported_ios(version)


@pytest.mark.parametrize("version", ["16.7", "17.0", "17.3.1"])
def test_unsupported_ios(version):
    with pytest.raises(HostError) as e:
        require_supported_ios(version)
    assert e.value.code == "UNSUPPORTED_IOS"
