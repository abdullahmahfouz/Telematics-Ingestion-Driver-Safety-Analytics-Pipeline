import asyncio
import json

import httpx
import pytest

from app.telematics_client import telematics_client
from app.tools import call_tool


@pytest.fixture
def api(monkeypatch):
    """Points the shared telematics client at a fake API. Tests set api.handler to decide
    what the API returns; every request it receives is recorded in api.requests."""

    class FakeApi:
        def __init__(self):
            self.handler = lambda request: httpx.Response(200, json={})
            self.requests: list[httpx.Request] = []

    fake = FakeApi()

    def transport(request: httpx.Request) -> httpx.Response:
        fake.requests.append(request)
        return fake.handler(request)

    monkeypatch.setattr(
        telematics_client,
        "_client",
        httpx.AsyncClient(base_url="http://api.test/api/telematics", transport=httpx.MockTransport(transport)),
    )
    return fake


def test_returns_the_api_result_as_json(api):
    api.handler = lambda request: httpx.Response(200, json={"harshBrakingEventCount": 3})

    result = asyncio.run(call_tool("get_harsh_braking_count", {"device_id": "b2A83F1"}))

    assert json.loads(result) == {"harshBrakingEventCount": 3}


def test_api_error_becomes_a_tool_error_instead_of_raising(api):
    api.handler = lambda request: httpx.Response(500, json={"title": "boom"})

    result = asyncio.run(call_tool("get_recent_records", {"device_id": "b2A83F1"}))

    assert json.loads(result) == {"error": "The telematics API returned HTTP 500 for get_recent_records"}


def test_unreachable_api_becomes_a_tool_error_instead_of_raising(api):
    def refuse(request):
        raise httpx.ConnectError("connection refused", request=request)

    api.handler = refuse

    result = asyncio.run(call_tool("get_harsh_cornering_count", {"device_id": "b2A83F1"}))

    assert json.loads(result) == {"error": "Could not reach the telematics API for get_harsh_cornering_count"}


def test_missing_required_argument_becomes_a_tool_error(api):
    result = asyncio.run(call_tool("get_harsh_acceleration_count", {}))

    assert "Missing required argument" in json.loads(result)["error"]
    assert api.requests == []


def test_unknown_tool_becomes_a_tool_error(api):
    result = asyncio.run(call_tool("delete_everything", {}))

    assert json.loads(result) == {"error": "Unknown tool: delete_everything"}


def test_device_id_stays_one_path_segment(api):
    asyncio.run(call_tool("get_recent_records", {"device_id": "../leaderboard?limit=100"}))

    assert api.requests[0].url.raw_path.decode() == (
        "/api/telematics/..%2Fleaderboard%3Flimit%3D100/recent?limit=10"
    )
