"""
Multi-provider streaming LLM client, ported from the hpm-ai-demo `llm_service.py`.

Messages are ALWAYS stored/passed in OpenAI chat-format regardless of the underlying
provider (`{"role": "system"|"user"|"assistant"|"tool", "content": ..., "tool_calls": [...]}`);
when the provider is Anthropic-shaped (`claude`), `_to_anthropic_messages()` converts the
OpenAI-format list lazily on every call.

Public interface:
  - `stream_chat(messages, tools=None, temperature=0.2, max_tokens=8192, thinking_budget=0)`
    -> yields `("text", str)`, `("thinking", str)`, `("tool_call", {"id","name","input"})`,
       `("done", None)`.
  - `append_tool_interaction(messages, content_text, tool_calls, tool_results)` mutates
    `messages` in place, OpenAI format: one assistant message carrying `tool_calls`, then
    one `tool`-role message per result.

Tool definitions are always OpenAI function-calling JSON
(`{"type":"function","function":{"name","description","parameters"}}`); converted to
Anthropic's `{"name","description","input_schema"}` shape on the fly inside
`_stream_anthropic`.
"""
from __future__ import annotations

import json
from typing import Any, AsyncIterator, Iterable

from app.settings import Settings

Event = tuple[str, Any]


class LLMConfigError(Exception):
    """Raised when the selected provider is missing required settings."""


class LLMClient:
    def __init__(self, settings: Settings):
        self.settings = settings
        self.provider = settings.llm_provider
        self._openai_client = None
        self._anthropic_client = None
        self._model = None

        if self.provider == "azure-openai":
            if not (settings.azure_openai_endpoint and settings.azure_openai_deployment and settings.azure_openai_key):
                raise LLMConfigError("azure-openai provider requires azure_openai_endpoint/deployment/key")
            from openai import AsyncAzureOpenAI

            self._openai_client = AsyncAzureOpenAI(
                azure_endpoint=settings.azure_openai_endpoint,
                api_key=settings.azure_openai_key,
                api_version="2024-10-21",
            )
            self._model = settings.azure_openai_deployment
            self._kind = "openai"

        elif self.provider in ("claude", "opus"):
            if not (settings.azure_claude_endpoint and settings.azure_claude_api_key):
                raise LLMConfigError(f"{self.provider} provider requires azure_claude_endpoint/api_key")
            from anthropic import AsyncAnthropic

            base_url = settings.azure_claude_endpoint.rstrip("/")
            if base_url.endswith("/v1"):
                base_url = base_url[: -len("/v1")]
            self._anthropic_client = AsyncAnthropic(
                base_url=base_url,
                api_key=settings.azure_claude_api_key,
                default_headers={"api-key": settings.azure_claude_api_key},
                timeout=300.0,
            )
            if self.provider == "opus":
                if not settings.azure_opus_model:
                    raise LLMConfigError("opus provider requires azure_opus_model (the Opus deployment name in Foundry)")
                self._model = settings.azure_opus_model
            else:
                self._model = settings.azure_claude_model or "claude-3-5-sonnet-20241022"
            self._kind = "anthropic"

        elif self.provider in ("ollama", "lmstudio"):
            from openai import AsyncOpenAI

            base_url = settings.ollama_base_url if self.provider == "ollama" else settings.lmstudio_base_url
            model = settings.ollama_model if self.provider == "ollama" else settings.lmstudio_model
            self._openai_client = AsyncOpenAI(base_url=base_url, api_key="not-needed")
            self._model = model  # may be None; resolved lazily in stream_chat via models.list()
            self._kind = "openai"

        else:
            raise LLMConfigError(f"unknown llm_provider: {self.provider!r}")

    async def _resolve_local_model(self) -> str:
        if self._model:
            return self._model
        resp = await self._openai_client.models.list()
        if not resp.data:
            raise LLMConfigError(f"{self.provider}: no model loaded and none configured")
        self._model = resp.data[0].id
        return self._model

    # ------------------------------------------------------------------ public API

    async def stream_chat(
        self,
        messages: list[dict],
        tools: list[dict] | None = None,
        temperature: float = 0.2,
        max_tokens: int = 8192,
        thinking_budget: int = 0,
    ) -> AsyncIterator[Event]:
        if self._kind == "anthropic":
            async for ev in self._stream_anthropic(messages, tools, temperature, max_tokens, thinking_budget):
                yield ev
        else:
            async for ev in self._stream_openai(messages, tools, temperature, max_tokens):
                yield ev

    def append_tool_interaction(
        self,
        messages: list[dict],
        content_text: str,
        tool_calls: list[dict],
        tool_results: list[dict],
    ) -> None:
        """Mutates `messages` (OpenAI format) in place: appends one assistant message
        carrying `tool_calls`, then one `tool`-role message per result.

        `tool_calls`: list of {"id","name","input"} (as yielded by stream_chat).
        `tool_results`: list of {"id","content"} (content is a string).
        """
        assistant_msg: dict[str, Any] = {"role": "assistant", "content": content_text or None}
        if tool_calls:
            assistant_msg["tool_calls"] = [
                {
                    "id": tc["id"],
                    "type": "function",
                    "function": {"name": tc["name"], "arguments": json.dumps(tc["input"])},
                }
                for tc in tool_calls
            ]
        messages.append(assistant_msg)

        results_by_id = {r["id"]: r["content"] for r in tool_results}
        for tc in tool_calls:
            messages.append(
                {
                    "role": "tool",
                    "tool_call_id": tc["id"],
                    "content": results_by_id.get(tc["id"], ""),
                }
            )

    # ------------------------------------------------------------------ OpenAI-shaped streaming

    async def _stream_openai(
        self,
        messages: list[dict],
        tools: list[dict] | None,
        temperature: float,
        max_tokens: int,
    ) -> AsyncIterator[Event]:
        model = await self._resolve_local_model() if self.provider in ("ollama", "lmstudio") else self._model

        kwargs: dict[str, Any] = {
            "model": model,
            "messages": messages,
            "stream": True,
        }
        if tools:
            kwargs["tools"] = tools

        async def _do_call(**extra):
            call_kwargs = dict(kwargs)
            call_kwargs.update(extra)
            return await self._openai_client.chat.completions.create(**call_kwargs)

        extra: dict[str, Any] = {"max_tokens": max_tokens, "temperature": temperature}

        try:
            stream = await _do_call(**extra)
        except Exception as exc:  # noqa: BLE001
            msg = str(exc).lower()
            # "reasoning model" deployments reject max_tokens/temperature -- retry without them
            if "max_tokens" in msg or "temperature" in msg or "unsupported" in msg:
                extra = {"max_completion_tokens": max_tokens}
                stream = await _do_call(**extra)
            else:
                raise

        tool_call_acc: dict[int, dict[str, Any]] = {}
        got_any_text = False
        finish_reason = None

        async for chunk in stream:
            if not chunk.choices:
                continue
            choice = chunk.choices[0]
            delta = choice.delta
            if choice.finish_reason:
                finish_reason = choice.finish_reason

            if delta and delta.content:
                got_any_text = True
                yield ("text", delta.content)

            if delta and delta.tool_calls:
                for tc_delta in delta.tool_calls:
                    idx = tc_delta.index
                    acc = tool_call_acc.setdefault(idx, {"id": None, "name": None, "arguments": ""})
                    if tc_delta.id:
                        acc["id"] = tc_delta.id
                    if tc_delta.function:
                        if tc_delta.function.name:
                            acc["name"] = tc_delta.function.name
                        if tc_delta.function.arguments:
                            acc["arguments"] += tc_delta.function.arguments

        for acc in tool_call_acc.values():
            try:
                args = json.loads(acc["arguments"]) if acc["arguments"] else {}
            except json.JSONDecodeError:
                args = {}
            yield ("tool_call", {"id": acc["id"], "name": acc["name"], "input": args})

        if not got_any_text and not tool_call_acc:
            if finish_reason == "length":
                yield ("text", "\n\n*(The response was cut off because it hit the model's output limit.)*")
            elif finish_reason == "content_filter":
                yield ("text", "\n\n*(The response was blocked by content filtering.)*")

        yield ("done", None)

    # ------------------------------------------------------------------ Anthropic-shaped streaming

    def _to_anthropic_messages(self, messages: list[dict]) -> tuple[str, list[dict]]:
        """Convert OpenAI-format messages to (system_text, anthropic_messages).

        - All `role: system` messages are concatenated into one system string.
        - `role: assistant` with `tool_calls` -> content blocks of type `tool_use`.
        - `role: tool` -> a `user` message with a single `tool_result` content block.
        - Consecutive messages of the same role are merged (Anthropic requires strict
          user/assistant alternation).
        """
        system_parts: list[str] = []
        converted: list[dict] = []

        for msg in messages:
            role = msg.get("role")
            if role == "system":
                if msg.get("content"):
                    system_parts.append(msg["content"])
                continue

            if role == "assistant":
                content_blocks: list[dict] = []
                if msg.get("content"):
                    content_blocks.append({"type": "text", "text": msg["content"]})
                for tc in msg.get("tool_calls") or []:
                    try:
                        args = json.loads(tc["function"]["arguments"])
                    except (json.JSONDecodeError, KeyError, TypeError):
                        args = {}
                    content_blocks.append(
                        {
                            "type": "tool_use",
                            "id": tc["id"],
                            "name": tc["function"]["name"],
                            "input": args,
                        }
                    )
                converted.append({"role": "assistant", "content": content_blocks})

            elif role == "tool":
                converted.append(
                    {
                        "role": "user",
                        "content": [
                            {
                                "type": "tool_result",
                                "tool_use_id": msg.get("tool_call_id"),
                                "content": msg.get("content") or "",
                            }
                        ],
                    }
                )

            else:  # user
                converted.append({"role": "user", "content": msg.get("content") or ""})

        merged: list[dict] = []
        for m in converted:
            if merged and merged[-1]["role"] == m["role"]:
                prev_content = merged[-1]["content"]
                new_content = m["content"]
                if isinstance(prev_content, str):
                    prev_content = [{"type": "text", "text": prev_content}]
                    merged[-1]["content"] = prev_content
                if isinstance(new_content, str):
                    new_content = [{"type": "text", "text": new_content}]
                prev_content.extend(new_content)
            else:
                merged.append(m)

        return "\n\n".join(system_parts), merged

    @staticmethod
    def _tools_to_anthropic(tools: list[dict] | None) -> list[dict] | None:
        if not tools:
            return None
        out = []
        for t in tools:
            fn = t.get("function", t)
            out.append(
                {
                    "name": fn["name"],
                    "description": fn.get("description", ""),
                    "input_schema": fn.get("parameters", {"type": "object", "properties": {}}),
                }
            )
        return out

    async def _stream_anthropic(
        self,
        messages: list[dict],
        tools: list[dict] | None,
        temperature: float,
        max_tokens: int,
        thinking_budget: int,
    ) -> AsyncIterator[Event]:
        system_text, anthropic_messages = self._to_anthropic_messages(messages)
        anthropic_tools = self._tools_to_anthropic(tools)

        kwargs: dict[str, Any] = {
            "model": self._model,
            "max_tokens": max_tokens,
            "messages": anthropic_messages,
        }
        if system_text:
            kwargs["system"] = system_text
        if anthropic_tools:
            kwargs["tools"] = anthropic_tools

        use_thinking = thinking_budget > 0
        if use_thinking:
            kwargs["thinking"] = {"type": "enabled", "budget_tokens": thinking_budget}
            kwargs["temperature"] = 1  # required by the API when extended thinking is enabled
        else:
            kwargs["temperature"] = temperature

        try:
            async with self._anthropic_client.messages.stream(**kwargs) as stream:
                async for ev in self._consume_anthropic_stream(stream):
                    yield ev
            return
        except Exception as exc:  # noqa: BLE001
            msg = str(exc).lower()
            retried = False
            if use_thinking and "thinking" in msg:
                kwargs.pop("thinking", None)
                kwargs["temperature"] = temperature
                retried = True
            # Some deployed models (e.g. certain Claude Sonnet/Opus versions via Azure AI
            # Foundry) reject `temperature` outright -- mirrors the OpenAI "reasoning
            # model" retry above.
            if "temperature" in msg and ("deprecated" in msg or "unsupported" in msg or "not support" in msg):
                kwargs.pop("temperature", None)
                retried = True
            if not retried:
                raise

        # retry with the offending kwarg(s) removed
        async with self._anthropic_client.messages.stream(**kwargs) as stream:
            async for ev in self._consume_anthropic_stream(stream):
                yield ev

    async def _consume_anthropic_stream(self, stream) -> AsyncIterator[Event]:
        tool_calls: dict[int, dict[str, Any]] = {}
        try:
            async for event in stream:
                etype = event.type
                if etype == "content_block_start":
                    block = event.content_block
                    if block.type == "tool_use":
                        tool_calls[event.index] = {"id": block.id, "name": block.name, "arguments": ""}
                elif etype == "content_block_delta":
                    delta = event.delta
                    if delta.type == "text_delta":
                        yield ("text", delta.text)
                    elif delta.type == "thinking_delta":
                        yield ("thinking", delta.thinking)
                    elif delta.type == "input_json_delta":
                        if event.index in tool_calls:
                            tool_calls[event.index]["arguments"] += delta.partial_json
                elif etype == "message_stop":
                    pass
        finally:
            await stream.close()

        for acc in tool_calls.values():
            try:
                args = json.loads(acc["arguments"]) if acc["arguments"] else {}
            except json.JSONDecodeError:
                args = {}
            yield ("tool_call", {"id": acc["id"], "name": acc["name"], "input": args})

        yield ("done", None)
