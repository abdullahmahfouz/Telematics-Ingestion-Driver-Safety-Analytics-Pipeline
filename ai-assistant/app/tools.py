import json
import logging
from typing import Any

import httpx

from app.telematics_client import telematics_client

logger = logging.getLogger("assistant.tools")

TOOL_SCHEMAS: list[dict[str, Any]] = [
    {
        "type": "function",
        "function": {
            "name": "get_recent_records",
            "description": "Get the most recent telemetry readings for a device, newest first.",
            "parameters": {
                "type": "object",
                "properties": {
                    "device_id": {"type": "string", "description": "The device ID, e.g. b2A83F1"},
                    "limit": {"type": "integer", "description": "How many readings to return", "default": 10},
                },
                "required": ["device_id"],
            },
        },
    },
    {
        "type": "function",
        "function": {
            "name": "get_harsh_braking_count",
            "description": "Count how many harsh-braking events a device has had within a trailing time window.",
            "parameters": {
                "type": "object",
                "properties": {
                    "device_id": {"type": "string", "description": "The device ID, e.g. b2A83F1"},
                    "since_hours": {
                        "type": "integer",
                        "description": "Lookback window in hours",
                        "default": 24,
                    },
                },
                "required": ["device_id"],
            },
        },
    },
    {
        "type": "function",
        "function": {
            "name": "get_harsh_cornering_count",
            "description": "Count how many harsh-cornering events a device has had within a trailing time window.",
            "parameters": {
                "type": "object",
                "properties": {
                    "device_id": {"type": "string", "description": "The device ID, e.g. b2A83F1"},
                    "since_hours": {
                        "type": "integer",
                        "description": "Lookback window in hours",
                        "default": 24,
                    },
                },
                "required": ["device_id"],
            },
        },
    },
    {
        "type": "function",
        "function": {
            "name": "get_harsh_acceleration_count",
            "description": "Count how many harsh-acceleration events a device has had within a trailing time window.",
            "parameters": {
                "type": "object",
                "properties": {
                    "device_id": {"type": "string", "description": "The device ID, e.g. b2A83F1"},
                    "since_hours": {
                        "type": "integer",
                        "description": "Lookback window in hours",
                        "default": 24,
                    },
                },
                "required": ["device_id"],
            },
        },
    },
]


async def call_tool(name: str, arguments: dict[str, Any], auth_token: str | None = None) -> str:
    """Executes one tool call and returns its result as a JSON string, ready to
    hand back to the model as a tool message.

    Never raises for a failed lookup: the failure comes back as {"error": ...} so the
    model can still answer with whatever the other tool calls returned, and say what it
    couldn't get, instead of one bad lookup failing the whole question."""
    try:
        result = await _run_tool(name, arguments, auth_token)
    except KeyError as exc:
        return json.dumps({"error": f"Missing required argument {exc} for {name}"})
    except httpx.HTTPStatusError as exc:
        logger.warning("Tool %s failed: API returned %s", name, exc.response.status_code)
        return json.dumps({"error": f"The telematics API returned HTTP {exc.response.status_code} for {name}"})
    except httpx.HTTPError as exc:
        logger.warning("Tool %s failed: %s", name, type(exc).__name__)
        return json.dumps({"error": f"Could not reach the telematics API for {name}"})

    return json.dumps(result)


async def _run_tool(name: str, arguments: dict[str, Any], auth_token: str | None) -> Any:
    if name == "get_recent_records":
        return await telematics_client.get_recent_records(
            device_id=arguments["device_id"], limit=arguments.get("limit", 10), auth_token=auth_token
        )
    if name == "get_harsh_braking_count":
        return await telematics_client.get_harsh_braking_count(
            device_id=arguments["device_id"], since_hours=arguments.get("since_hours", 24), auth_token=auth_token
        )
    if name == "get_harsh_cornering_count":
        return await telematics_client.get_harsh_cornering_count(
            device_id=arguments["device_id"], since_hours=arguments.get("since_hours", 24), auth_token=auth_token
        )
    if name == "get_harsh_acceleration_count":
        return await telematics_client.get_harsh_acceleration_count(
            device_id=arguments["device_id"], since_hours=arguments.get("since_hours", 24), auth_token=auth_token
        )
    return {"error": f"Unknown tool: {name}"}
