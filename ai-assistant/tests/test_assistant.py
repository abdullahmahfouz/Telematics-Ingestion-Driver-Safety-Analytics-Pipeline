import asyncio
import json
from types import SimpleNamespace

import httpx
import pytest
from openai.types.chat import ChatCompletionMessage, ChatCompletionMessageToolCall
from openai.types.chat.chat_completion_message_tool_call import Function

from app import assistant
from app.telematics_client import telematics_client


def _completion(message: ChatCompletionMessage) -> SimpleNamespace:
    return SimpleNamespace(choices=[SimpleNamespace(message=message, finish_reason="stop")])


def _tool_call(call_id: str, name: str, arguments: str) -> ChatCompletionMessageToolCall:
    return ChatCompletionMessageToolCall(id=call_id, type="function", function=Function(name=name, arguments=arguments))


@pytest.fixture
def model(monkeypatch):
    """Replaces Gemini: the first call asks for model.tool_calls, the second returns a final
    answer. Every messages list the model was sent is kept in model.calls."""

    class FakeModel:
        def __init__(self):
            self.tool_calls: list[ChatCompletionMessageToolCall] = []
            self.calls: list[list[dict]] = []

    fake = FakeModel()

    async def create(**kwargs):
        fake.calls.append(list(kwargs["messages"]))
        if len(fake.calls) == 1:
            return _completion(ChatCompletionMessage(role="assistant", content=None, tool_calls=fake.tool_calls))
        return _completion(ChatCompletionMessage(role="assistant", content="Final answer"))

    monkeypatch.setattr(assistant.client.chat.completions, "create", create)
    return fake


@pytest.fixture
def api(monkeypatch):
    def handler(request: httpx.Request) -> httpx.Response:
        if request.url.path.endswith("/harsh-braking-count"):
            return httpx.Response(200, json={"harshBrakingEventCount": 2})
        return httpx.Response(503)

    monkeypatch.setattr(
        telematics_client,
        "_client",
        httpx.AsyncClient(base_url="http://api.test/api/telematics", transport=httpx.MockTransport(handler)),
    )


def _tool_results(messages: list[dict]) -> dict[str, dict]:
    return {m["tool_call_id"]: json.loads(m["content"]) for m in messages if m["role"] == "tool"}


def test_one_failing_lookup_does_not_fail_the_whole_answer(model, api):
    # Regression: an HTTP error from any one tool call used to propagate out of ask(), so the
    # user got a 502 even though the other lookups had succeeded.
    model.tool_calls = [
        _tool_call("call-1", "get_harsh_braking_count", '{"device_id": "b2A83F1"}'),
        _tool_call("call-2", "get_recent_records", '{"device_id": "b2A83F1"}'),
    ]

    answer, history = asyncio.run(assistant.ask("How is b2A83F1 driving?"))

    assert answer == "Final answer"
    results = _tool_results(model.calls[1])
    assert results["call-1"] == {"harshBrakingEventCount": 2}
    assert "error" in results["call-2"]
    assert history[-1] == {"role": "assistant", "content": "Final answer"}


def test_malformed_tool_arguments_do_not_fail_the_whole_answer(model, api):
    model.tool_calls = [
        _tool_call("call-1", "get_harsh_braking_count", '{"device_id": '),
        _tool_call("call-2", "get_harsh_braking_count", '{"device_id": "b2A83F1"}'),
    ]

    answer, _ = asyncio.run(assistant.ask("How many hard brakes?"))

    assert answer == "Final answer"
    results = _tool_results(model.calls[1])
    assert results["call-1"] == {"error": "Invalid JSON arguments for get_harsh_braking_count"}
    assert results["call-2"] == {"harshBrakingEventCount": 2}


def test_answers_directly_when_the_model_needs_no_tools(model, api, monkeypatch):
    async def create(**kwargs):
        return _completion(ChatCompletionMessage(role="assistant", content="Hello"))

    monkeypatch.setattr(assistant.client.chat.completions, "create", create)

    answer, _ = asyncio.run(assistant.ask("Hi"))

    assert answer == "Hello"
