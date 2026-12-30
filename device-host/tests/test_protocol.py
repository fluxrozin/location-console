import json

import pytest

from location_console_host.errors import HostError
from location_console_host.protocol import Request, coordinate, fingerprint, parse


def test_request_is_parsed():
    assert parse(b'{"id":1,"method":"hello","params":{"a":1}}\r\n') == Request(1, "hello", {"a": 1})
    assert parse(b'{"id":2,"method":"device.list"}').params == {}


@pytest.mark.parametrize(
    "line",
    [
        b"",
        b"{",
        b"[]",
        b"\xff\xfe",
        b"[" * 100_000,
        b'{"method":"hello"}',
        b'{"id":true,"method":"hello"}',
        b'{"id":"1","method":"hello"}',
        b'{"id":1}',
        b'{"id":1,"method":"hello","params":[]}',
    ],
)
def test_malformed_line_is_bad_request(line):
    with pytest.raises(HostError) as e:
        parse(line)
    assert e.value.code == "BAD_REQUEST"


@pytest.mark.parametrize(
    "lat,lon",
    [("NaN", "0"), ("Infinity", "0"), ("90.1", "0"), ("0", "-180.1"), ("true", "0"), ('"35"', "0"), ("null", "0"), ("1" + "0" * 400, "0")],
)
def test_invalid_coordinate_is_refused(lat, lon):
    with pytest.raises(HostError) as e:
        coordinate(json.loads(f'{{"latitude":{lat},"longitude":{lon}}}'))
    assert e.value.code == "INVALID_COORDINATE"


def test_missing_coordinate_is_refused():
    with pytest.raises(HostError) as e:
        coordinate({"latitude": 1})
    assert e.value.code == "INVALID_COORDINATE"


def test_limits_and_integers_are_accepted():
    assert coordinate({"latitude": -90, "longitude": 180}) == (-90.0, 180.0)


def test_fingerprint_ignores_hyphen_and_depends_on_salt():
    assert fingerprint("aa", "0000-1111") == fingerprint("aa", "00001111")
    assert fingerprint("aa", "0000-1111") != fingerprint("bb", "0000-1111")
    assert len(fingerprint("aa", "x")) == 64
