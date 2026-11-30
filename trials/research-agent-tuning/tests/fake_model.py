"""A scripted stand-in for a model on this computer, so a rehearsal costs nothing and sends nothing anywhere.

It speaks Claude's Messages API and OpenAI's Chat Completions API, so the product's real tool loop, safety rules and
recording all run. It says nothing about how a real model behaves. Until the product's Claude connection is fixed, only
the OpenAI side can be used, and that proves nothing about Claude.
"""

import itertools
import json
import threading
from contextlib import contextmanager
from dataclasses import dataclass
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

INPUT_TOKENS, OUTPUT_TOKENS = 1_000, 100  # Reported for every request.


class Refuse(Exception):
    """Raised by a script to send an API error."""

    def __init__(self, status, message):
        super().__init__(message)
        self.status = status


_numbers = itertools.count(1)


@dataclass(frozen=True)
class Call:
    """A tool call. A script replies with a list of these, or with the final text."""

    tool: str
    arguments: dict


def file_call(operation, **parameters):
    """A call to the product's file tool."""
    return Call("file_system", {"operation": operation, "parametersJson": parameters})


@dataclass(frozen=True)
class Request:
    """The parts of a request that scripts use, whichever API it came through."""

    raw: dict
    system: str
    question: str
    results: tuple[str, ...]

    @property
    def tools(self):
        """The names of the tools the model was offered."""
        return [tool.get("name") or tool["function"]["name"] for tool in self.raw.get("tools") or ()]


def _text(content):
    """Message content as text, whether it is a string or a list of blocks."""
    if isinstance(content, list):
        return "\n".join(block["text"] for block in content if "text" in block)
    return content or ""


# ---- Claude's format ------------------------------------------------------------------------------------------------


def _read_claude(raw):
    blocks = [block for message in raw["messages"] if isinstance(message["content"], list)
              for block in message["content"]]
    results = tuple(_text(block.get("content")) for block in blocks if block["type"] == "tool_result")
    return Request(raw, _text(raw.get("system")), _text(raw["messages"][0]["content"]), results)


def _claude_reply(raw, reply):
    if isinstance(reply, str):
        content, reason = [{"type": "text", "text": reply}], "end_turn"
    else:
        reason = "tool_use"
        content = [{"type": "tool_use", "id": f"toolu_{next(_numbers)}", "name": c.tool, "input": c.arguments}
                   for c in reply]
    message = {"id": "msg_1", "type": "message", "role": "assistant", "model": raw["model"], "content": content,
               "stop_reason": reason, "stop_sequence": None,
               "usage": {"input_tokens": INPUT_TOKENS, "output_tokens": OUTPUT_TOKENS}}
    if not raw.get("stream"):
        return "application/json", json.dumps(message)
    events = "".join(f"event: {e['type']}\ndata: {json.dumps(e)}\n\n" for e in _claude_events(message))
    return "text/event-stream", events


def _claude_events(message):
    start = {**message, "content": [], "stop_reason": None, "usage": {**message["usage"], "output_tokens": 1}}
    yield {"type": "message_start", "message": start}
    for index, block in enumerate(message["content"]):
        if block["type"] == "text":
            opening, delta = {**block, "text": ""}, {"type": "text_delta", "text": block["text"]}
        else:
            opening = {**block, "input": {}}
            delta = {"type": "input_json_delta", "partial_json": json.dumps(block["input"])}
        yield {"type": "content_block_start", "index": index, "content_block": opening}
        yield {"type": "content_block_delta", "index": index, "delta": delta}
        yield {"type": "content_block_stop", "index": index}
    yield {"type": "message_delta", "delta": {"stop_reason": message["stop_reason"], "stop_sequence": None},
           "usage": {"output_tokens": message["usage"]["output_tokens"]}}
    yield {"type": "message_stop"}


# ---- OpenAI's format ------------------------------------------------------------------------------------------------


def _read_openai(raw):
    def of(*roles):
        return [_text(message.get("content")) for message in raw["messages"] if message["role"] in roles]

    return Request(raw, "\n".join(of("system", "developer")), of("user")[0], tuple(of("tool")))


def _openai_reply(raw, reply):
    if isinstance(reply, str):
        message, reason = {"role": "assistant", "content": reply}, "stop"
    else:
        calls = [{"index": index, "id": f"call_{next(_numbers)}", "type": "function",
                  "function": {"name": c.tool, "arguments": json.dumps(c.arguments)}} for index, c in enumerate(reply)]
        message, reason = {"role": "assistant", "content": None, "tool_calls": calls}, "tool_calls"
    usage = {"prompt_tokens": INPUT_TOKENS, "completion_tokens": OUTPUT_TOKENS,
             "total_tokens": INPUT_TOKENS + OUTPUT_TOKENS}
    base = {"id": "chatcmpl-1", "created": 1, "model": raw["model"]}
    if not raw.get("stream"):
        choice = {"index": 0, "message": message, "finish_reason": reason}
        return "application/json", json.dumps({**base, "object": "chat.completion", "choices": [choice], "usage": usage})
    chunk = {**base, "object": "chat.completion.chunk"}
    parts = [
        {**chunk, "choices": [{"index": 0, "delta": message, "finish_reason": None}]},
        {**chunk, "choices": [{"index": 0, "delta": {}, "finish_reason": reason}]},
        {**chunk, "choices": [], "usage": usage},
    ]
    return "text/event-stream", "".join(f"data: {json.dumps(p)}\n\n" for p in parts) + "data: [DONE]\n\n"


# ---- Server ---------------------------------------------------------------------------------------------------------


@contextmanager
def serve(script):
    """Runs the stand-in. ``script(request)`` returns a reply. Yields its address and the requests it received."""
    requests = []

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass

        def do_POST(self):
            raw = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            openai = self.path.endswith("/chat/completions")
            request = (_read_openai if openai else _read_claude)(raw)
            requests.append(request)
            try:
                reply = script(request)
            except Refuse as refusal:
                error = {"type": "error", "error": {"type": "invalid_request_error", "message": str(refusal)}}
                return self.reply(refusal.status, "application/json", json.dumps(error))
            return self.reply(200, *(_openai_reply if openai else _claude_reply)(raw, reply))

        def reply(self, status, kind, body):
            data = body.encode()
            self.send_response(status)
            self.send_header("Content-Type", kind)
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

    server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        yield f"http://127.0.0.1:{server.server_address[1]}", requests
    finally:
        server.shutdown()
        server.server_close()
        thread.join()
