"""JSON Lines の要求の検証と、応答・イベントの組み立て。形式は docs/ipc.md。"""

import hashlib
import json
from dataclasses import dataclass, field
from typing import Any

from location_console_host.errors import HostError

PROTOCOL = 1


@dataclass(frozen=True)
class Request:
    id: int
    method: str
    params: dict[str, Any] = field(default_factory=dict)


def bad_request(message: str) -> HostError:
    return HostError("BAD_REQUEST", message, retryable=False)


def parse(line: bytes) -> Request:
    try:
        data = json.loads(line)
    except (ValueError, RecursionError) as e:
        raise bad_request("要求が JSON ではありません。") from e
    if not isinstance(data, dict):
        raise bad_request("要求の形式が正しくありません。")
    request_id, method, params = data.get("id"), data.get("method"), data.get("params", {})
    if type(request_id) is not int or not isinstance(method, str) or not isinstance(params, dict):
        raise bad_request("要求の形式が正しくありません。")
    return Request(request_id, method, params)


def text(params: dict[str, Any], name: str) -> str:
    value = params.get(name)
    if not isinstance(value, str):
        raise bad_request(f"{name} がありません。")
    return value


def coordinate(params: dict[str, Any]) -> tuple[float, float]:
    return _degrees(params.get("latitude"), 90), _degrees(params.get("longitude"), 180)


def _degrees(value: Any, limit: int) -> float:
    # bool は int の派生なので type で見る。NaN と無限大は範囲の比較で落ちる。
    if type(value) not in (int, float) or not -limit <= value <= limit:
        raise HostError("INVALID_COORDINATE", "座標が正しくありません。", retryable=False)
    return float(value)


def salt(params: dict[str, Any]) -> str:
    value = text(params, "salt")
    try:
        valid = len(bytes.fromhex(value)) >= 16
    except ValueError:
        valid = False
    if not valid:
        raise bad_request("salt が正しくありません。")
    return value


def fingerprint(salt: str, udid: str) -> str:
    """端末の同一性だけを確かめる値。UDID そのものは外に出さない。"""
    return hashlib.sha256((salt + udid.replace("-", "")).encode()).hexdigest()


def success(request_id: int, result: dict[str, Any]) -> dict[str, Any]:
    return {"id": request_id, "ok": True, "result": result}


def failure(request_id: int | None, error: HostError, location: str | None) -> dict[str, Any]:
    return {"id": request_id, "ok": False, "error": {**error_body(error), "location": location}}


def error_body(error: HostError) -> dict[str, Any]:
    return {"code": error.code, "message": error.message, "retryable": error.retryable}
