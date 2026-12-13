using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Infrastructure.AI.Tests.Egress.Support;

namespace Infrastructure.AI.Tests.Factories.Support;

/// <summary>
/// A loopback server that answers Anthropic Messages API requests, as JSON or as server-sent events
/// depending on the request's own <c>stream</c> flag, and records every request it receives.
/// </summary>
/// <remarks>
/// Replies are returned in order and the last one repeats. Anthropic's streaming documentation shows two
/// shapes for the usage in <c>message_delta</c>: the output count alone, and every count repeated. Both
/// are cumulative, so adding them to the <c>message_start</c> counts is wrong in either case. A reply
/// repeats every count unless built with <see cref="AnthropicStubReply.WithOutputOnlyDeltaUsage"/>.
/// </remarks>
internal sealed class AnthropicStubServer : IDisposable
{
    private readonly LocalHttpListener _listener;
    private readonly ConcurrentQueue<StubRequest> _requests = new();
    private readonly AnthropicStubReply[] _replies;
    private int _received;

    public AnthropicStubServer(params AnthropicStubReply[] replies)
    {
        _replies = replies;
        _listener = new LocalHttpListener(HandleAsync);
    }

    /// <summary>The server's loopback address, with no trailing slash.</summary>
    public string BaseUrl => _listener.BaseUrl.TrimEnd('/');

    /// <summary>Every request received so far, oldest first.</summary>
    public IReadOnlyList<StubRequest> Requests => [.. _requests];

    public void Dispose() => _listener.Dispose();

    private async Task HandleAsync(HttpListenerContext context)
    {
        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        var body = JsonNode.Parse(await reader.ReadToEndAsync())!.AsObject();

        _requests.Enqueue(new StubRequest(
            context.Request.Url!.AbsolutePath,
            context.Request.Headers["x-api-key"],
            context.Request.Headers["Authorization"],
            context.Request.Headers["anthropic-version"],
            body)
        {
            Canary = context.Request.Headers["x-canary"]
        });

        var index = Interlocked.Increment(ref _received) - 1;
        var reply = _replies[Math.Min(index, _replies.Length - 1)];
        var streaming = reply.Status == HttpStatusCode.OK && body["stream"]?.GetValue<bool>() == true;

        context.Response.StatusCode = (int)reply.Status;
        foreach (var (name, value) in reply.Headers)
            context.Response.Headers.Add(name, value);
        context.Response.ContentType = streaming ? "text/event-stream" : "application/json";
        var payload = Encoding.UTF8.GetBytes(streaming ? reply.ToEventStream() : reply.ToJson());
        context.Response.ContentLength64 = payload.Length;
        await context.Response.OutputStream.WriteAsync(payload);
    }
}

/// <summary>One request as the stub received it. A header sent twice arrives as one comma-joined value.</summary>
/// <remarks>
/// A failed assertion prints the requests it was given. This is a class, because the assertion library prints
/// every property of a record, and it prints only its path, because a bug could send a real key.
/// </remarks>
internal sealed class StubRequest(
    string path, string? apiKey, string? authorization, string? version, JsonObject body)
{
    public string Path { get; } = path;
    public string? ApiKey { get; } = apiKey;
    public string? Authorization { get; } = authorization;
    public string? Version { get; } = version;
    public JsonObject Body { get; } = body;

    /// <summary>A header only a test can have added, to show whether extra headers were sent.</summary>
    public string? Canary { get; init; }

    public override string ToString() => $"request to {Path}";
}

/// <summary>One Messages API reply, renderable as a single JSON body or as a stream of events.</summary>
internal sealed class AnthropicStubReply
{
    public const int InputTokens = 10;
    public const int OutputTokens = 5;
    public const int CacheCreationTokens = 20;
    public const int CacheReadTokens = 30;

    private readonly string _body;
    private readonly string _stopReason;

    private AnthropicStubReply(HttpStatusCode status, string body, string stopReason = "end_turn")
    {
        Status = status;
        _body = body;
        _stopReason = stopReason;

        // The shortest wait the SDK obeys; it ignores 0.
        Headers = status == HttpStatusCode.OK ? [] : [("retry-after-ms", "1")];
    }

    public HttpStatusCode Status { get; }

    /// <summary>
    /// The extra headers to send, where one name can appear twice. An error asks for the shortest wait unless a test
    /// chooses its own.
    /// </summary>
    public IReadOnlyList<(string Name, string Value)> Headers { get; private init; }

    private bool OutputOnlyDeltaUsage { get; init; }

    private string? StreamErrorType { get; init; }

    /// <summary>The same reply, whose streamed <c>message_delta</c> reports only the output count.</summary>
    public AnthropicStubReply WithOutputOnlyDeltaUsage() =>
        new(Status, _body, _stopReason) { OutputOnlyDeltaUsage = true };

    /// <summary>The same reply, with only these extra headers.</summary>
    public AnthropicStubReply WithHeaders(params (string Name, string Value)[] headers) =>
        new(Status, _body, _stopReason)
        {
            Headers = headers, OutputOnlyDeltaUsage = OutputOnlyDeltaUsage, StreamErrorType = StreamErrorType
        };

    /// <summary>A streamed reply that sends some text and then fails with an <c>error</c> event.</summary>
    public static AnthropicStubReply TextThenStreamError(string text, string errorType)
    {
        var reply = Text(text);
        return new AnthropicStubReply(reply.Status, reply._body) { StreamErrorType = errorType };
    }

    public static AnthropicStubReply Text(string text) =>
        new(HttpStatusCode.OK, $$"""[{"type":"text","text":"{{text}}"}]""");

    /// <summary>A text reply that stopped because it reached its <c>max_tokens</c> limit.</summary>
    public static AnthropicStubReply TextCutOff(string text) =>
        new(HttpStatusCode.OK, $$"""[{"type":"text","text":"{{text}}"}]""", "max_tokens");

    public static AnthropicStubReply ToolUse(string id, string name, string inputJson) =>
        new(HttpStatusCode.OK,
            $$"""[{"type":"tool_use","id":"{{id}}","name":"{{name}}","input":{{inputJson}}}]""",
            "tool_use");

    public static AnthropicStubReply ThinkingThenText(string thinking, string signature, string text) =>
        new(HttpStatusCode.OK,
            $$"""
            [{"type":"thinking","thinking":"{{thinking}}","signature":"{{signature}}"},
             {"type":"text","text":"{{text}}"}]
            """);

    public static AnthropicStubReply Error(int status, string type, string message) =>
        new((HttpStatusCode)status,
            $$$"""{"type":"error","error":{"type":"{{{type}}}","message":"{{{message}}}"}}""");

    public string ToJson()
    {
        if (Status != HttpStatusCode.OK)
            return _body;

        var message = Message(Blocks(), _stopReason, Usage(OutputTokens));
        return message.ToJsonString();
    }

    public string ToEventStream()
    {
        var events = new StringBuilder();
        Append(events, new JsonObject
        {
            ["type"] = "message_start",
            ["message"] = Message([], stopReason: null, Usage(outputTokens: 1))
        });

        var blocks = Blocks();
        for (var index = 0; index < blocks.Count; index++)
            AppendBlock(events, index, blocks[index]!.AsObject());

        if (StreamErrorType is not null)
        {
            Append(events, new JsonObject
            {
                ["type"] = "error",
                ["error"] = new JsonObject { ["type"] = StreamErrorType, ["message"] = "stub failure" }
            });
            return events.ToString();
        }

        Append(events, new JsonObject
        {
            ["type"] = "message_delta",
            ["delta"] = new JsonObject { ["stop_reason"] = _stopReason, ["stop_sequence"] = null },
            ["usage"] = OutputOnlyDeltaUsage
                ? new JsonObject { ["output_tokens"] = OutputTokens }
                : Usage(OutputTokens)
        });
        Append(events, new JsonObject { ["type"] = "message_stop" });
        return events.ToString();
    }

    private JsonArray Blocks() => JsonNode.Parse(_body)!.AsArray();

    private static JsonObject Message(JsonArray content, string? stopReason, JsonObject usage) => new()
    {
        ["id"] = "msg_stub",
        ["type"] = "message",
        ["role"] = "assistant",
        ["model"] = "stub-model",
        ["content"] = content,
        ["stop_reason"] = stopReason,
        ["stop_sequence"] = null,
        ["usage"] = usage
    };

    private static JsonObject Usage(int outputTokens) => new()
    {
        ["input_tokens"] = InputTokens,
        ["cache_creation_input_tokens"] = CacheCreationTokens,
        ["cache_read_input_tokens"] = CacheReadTokens,
        ["output_tokens"] = outputTokens
    };

    /// <summary>Streams a block the way the API does: an empty start, its deltas, then a stop.</summary>
    private static void AppendBlock(StringBuilder events, int index, JsonObject block)
    {
        var start = block.DeepClone().AsObject();
        JsonObject[] deltas;

        switch (block["type"]!.GetValue<string>())
        {
            case "tool_use":
                start["input"] = new JsonObject();
                deltas = [Delta("input_json_delta", "partial_json", block["input"]!.ToJsonString())];
                break;
            case "thinking":
                start["thinking"] = "";
                start["signature"] = "";
                deltas =
                [
                    Delta("thinking_delta", "thinking", block["thinking"]!.GetValue<string>()),
                    Delta("signature_delta", "signature", block["signature"]!.GetValue<string>())
                ];
                break;
            default:
                start["text"] = "";
                deltas = [Delta("text_delta", "text", block["text"]!.GetValue<string>())];
                break;
        }

        Append(events, new JsonObject
        {
            ["type"] = "content_block_start", ["index"] = index, ["content_block"] = start
        });
        foreach (var delta in deltas)
        {
            Append(events, new JsonObject
            {
                ["type"] = "content_block_delta", ["index"] = index, ["delta"] = delta
            });
        }

        Append(events, new JsonObject { ["type"] = "content_block_stop", ["index"] = index });
    }

    private static JsonObject Delta(string type, string field, string value) =>
        new() { ["type"] = type, [field] = value };

    private static void Append(StringBuilder events, JsonObject data) =>
        events.Append($"event: {data["type"]}\ndata: {data.ToJsonString()}\n\n");
}
