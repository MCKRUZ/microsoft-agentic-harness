using Application.AI.Common.Interfaces.Skills;
using Application.AI.Common.Middleware;
using Application.AI.Common.Models;
using Application.AI.Common.Services.Skills;
using Application.AI.Common.Tests.Fakes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Application.AI.Common.Tests.Middleware;

/// <summary>
/// Tests for <see cref="SkillPrerequisiteMiddleware"/> covering tool filtering
/// when prerequisites are unmet, tool unlocking on completion, completion detection
/// from LLM responses, transitive prerequisites, and options immutability.
/// </summary>
public sealed class SkillPrerequisiteMiddlewareTests
{
    private ChatOptions? _capturedOptions;

    private SkillPrerequisiteMiddleware CreateMiddleware(
        SkillPrerequisiteMap map,
        ISkillCompletionTracker tracker,
        string conversationId,
        ChatResponse? response = null)
    {
        var inner = new CapturingChatClient(
            opts => _capturedOptions = opts,
            response ?? CreateEmptyResponse());

        return new SkillPrerequisiteMiddleware(
            inner, tracker, map, conversationId,
            NullLogger<SkillPrerequisiteMiddleware>.Instance);
    }

    [Fact]
    public async Task FiltersToolsFromBlockedSkills()
    {
        // "validate" has a completion tool, so it's NOT automatically complete.
        // "deploy" depends on "validate", and "validate" hasn't been marked complete.
        var map = CreateMap(
            CreateEntry("validate", [], "check", ["check"]),
            CreateEntry("deploy", ["validate"], null, ["deploy_exec"]));
        var tracker = new InMemorySkillCompletionTracker();
        var middleware = CreateMiddleware(map, tracker, "conv1");

        var options = new ChatOptions { Tools = [CreateTool("check"), CreateTool("deploy_exec")] };
        await middleware.GetResponseAsync([], options);

        Assert.NotNull(_capturedOptions?.Tools);
        Assert.Single(_capturedOptions.Tools);
        Assert.Equal("check", _capturedOptions.Tools[0].Name);
    }

    [Fact]
    public async Task UnlocksToolsWhenPrerequisiteIsCompleted()
    {
        var map = CreateMap(
            CreateEntry("validate", [], "check", ["check"]),
            CreateEntry("deploy", ["validate"], null, ["deploy_exec"]));
        var tracker = new InMemorySkillCompletionTracker();
        tracker.MarkCompleted("conv1", "validate");
        var middleware = CreateMiddleware(map, tracker, "conv1");

        var options = new ChatOptions { Tools = [CreateTool("check"), CreateTool("deploy_exec")] };
        await middleware.GetResponseAsync([], options);

        Assert.Equal(2, _capturedOptions!.Tools!.Count);
    }

    [Fact]
    public async Task GetResponseAsync_NextCallCarriesTheResultOfTheModelsCompletionCall_MarksTheSkillComplete()
    {
        // Arrange: the model asks for the completion tool; the loop runs it and sends its result on the next call.
        var map = CreateMap(
            CreateEntry("validate", [], "run_validation", ["run_validation"]));
        var tracker = new InMemorySkillCompletionTracker();
        var reply = CreateResponseWithToolCall("run_validation");
        var middleware = CreateMiddleware(map, tracker, "conv1", reply);
        var options = new ChatOptions { Tools = [CreateTool("run_validation")] };
        await middleware.GetResponseAsync([], options);

        // Act
        await middleware.GetResponseAsync(WithResultFor(reply), options);

        // Assert
        Assert.True(tracker.IsCompleted("conv1", "validate"));
    }

    [Fact]
    public async Task GetResponseAsync_AnotherMessageCallsTheModelBetweenTheCallAndItsResult_StillMarksTheSkillComplete()
    {
        // Arrange: the pipeline is built once per agent and reused, so a second message can call the model through
        // this middleware while the first message's tool loop is running its completion tool.
        var map = CreateMap(
            CreateEntry("validate", [], "run_validation", ["run_validation"]));
        var tracker = new InMemorySkillCompletionTracker();
        var middleware = new SkillPrerequisiteMiddleware(
            new FakeChatClient().EnqueueResponseWithToolCall("run_validation", "call-a").WithDefaultResponse("done"),
            tracker, map, "conv1", NullLogger<SkillPrerequisiteMiddleware>.Instance);
        var options = new ChatOptions { Tools = [CreateTool("run_validation")] };
        var first = new TurnTokenSpend();
        ChatResponse reply;
        using (TurnTokenSpend.Begin(first))
            reply = await middleware.GetResponseAsync([new ChatMessage(ChatRole.User, "validate")], options);
        using (TurnTokenSpend.Begin(new TurnTokenSpend()))
            await middleware.GetResponseAsync([new ChatMessage(ChatRole.User, "something else")], options);

        // Act
        using (TurnTokenSpend.Begin(first))
            await middleware.GetResponseAsync(WithResultFor(reply), options);

        // Assert
        Assert.True(tracker.IsCompleted("conv1", "validate"));
    }

    [Fact]
    public async Task GetResponseAsync_HistoryHoldsAResultForACallTheModelNeverMadeHere_DoesNotMarkTheSkillComplete()
    {
        // Arrange: a caller-supplied history claims the completion tool ran. Only a call the model made through this
        // middleware counts, so history alone cannot unlock the skills that wait on it.
        var map = CreateMap(
            CreateEntry("validate", [], "run_validation", ["run_validation"]));
        var tracker = new InMemorySkillCompletionTracker();
        var middleware = CreateMiddleware(map, tracker, "conv1");

        // Act
        await middleware.GetResponseAsync(
            WithResultFor(CreateResponseWithToolCall("run_validation")),
            new ChatOptions { Tools = [CreateTool("run_validation")] });

        // Assert
        Assert.False(tracker.IsCompleted("conv1", "validate"));
    }

    [Fact]
    public async Task GetResponseAsync_NextMessageReplaysAnUnrunCompletionCallWithAPlaceholder_DoesNotMarkTheSkillComplete()
    {
        // Arrange: the model asked for the completion tool on a call whose loop did not run it (its last round, or
        // after the token ceiling). A saved conversation replays that call with a placeholder result, and the user's
        // next message follows it.
        var map = CreateMap(
            CreateEntry("validate", [], "run_validation", ["run_validation"]));
        var tracker = new InMemorySkillCompletionTracker();
        var reply = CreateResponseWithToolCall("run_validation");
        var middleware = CreateMiddleware(map, tracker, "conv1", reply);
        var options = new ChatOptions { Tools = [CreateTool("run_validation")] };
        await middleware.GetResponseAsync([], options);
        ChatMessage[] nextMessage = [.. WithResultFor(reply), new(ChatRole.User, "carry on")];

        // Act
        await middleware.GetResponseAsync(nextMessage, options);

        // Assert
        Assert.False(tracker.IsCompleted("conv1", "validate"));
    }

    [Fact]
    public async Task GetResponseAsync_NextCallCarriesNoResultForTheCompletionCall_DoesNotMarkTheSkillComplete()
    {
        // Arrange: the model asks for the completion tool, but the next call carries only another tool's result.
        var map = CreateMap(
            CreateEntry("validate", [], "run_validation", ["read_docs", "run_validation"]));
        var tracker = new InMemorySkillCompletionTracker();
        var middleware = CreateMiddleware(map, tracker, "conv1", CreateResponseWithToolCall("run_validation"));
        var options = new ChatOptions { Tools = [CreateTool("read_docs"), CreateTool("run_validation")] };
        await middleware.GetResponseAsync([], options);

        // Act
        await middleware.GetResponseAsync(WithResultFor(CreateResponseWithToolCall("read_docs")), options);

        // Assert
        Assert.False(tracker.IsCompleted("conv1", "validate"));
    }

    [Fact]
    public async Task GetResponseAsync_ResponseOnlyAsksForTheCompletionTool_DoesNotMarkTheSkillComplete()
    {
        // Arrange: asking for the tool is not running it; the tool loop may decline to run the call.
        var map = CreateMap(
            CreateEntry("validate", [], "run_validation", ["run_validation"]));
        var tracker = new InMemorySkillCompletionTracker();
        var middleware = CreateMiddleware(map, tracker, "conv1", CreateResponseWithToolCall("run_validation"));

        // Act
        await middleware.GetResponseAsync([], new ChatOptions { Tools = [CreateTool("run_validation")] });

        // Assert
        Assert.False(tracker.IsCompleted("conv1", "validate"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetResponseAsync_ModelCallsAToolWithheldForAnUnmetPrerequisite_TheToolIsNotRun(bool streaming)
    {
        // Arrange: "deploy" waits on "validate", so deploy_exec is withheld. The model asks for it anyway, by a name
        // it could have seen earlier. The tool loop matches calls against its own tool list, which still has it.
        var runs = new List<string>();
        var model = ModelCalling("deploy_exec");
        var client = ToolLoop(model, ValidateThenDeploy(), new InMemorySkillCompletionTracker());

        // Act
        await RunAsync(client, streaming, OptionsWith(runs, "check", "deploy_exec"));

        // Assert
        Assert.DoesNotContain("deploy_exec", runs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetResponseAsync_ModelCallsAWithheldCompletionTool_DoesNotMarkItsSkillComplete(bool streaming)
    {
        // Arrange: "deploy" waits on "validate", so its completion tool deploy_done is withheld. The model asks for it
        // anyway and is told it is not available. That reply is a result, but the tool did not run, so "deploy" must
        // stay incomplete and "release", which waits on it, must stay locked.
        var runs = new List<string>();
        var tracker = new InMemorySkillCompletionTracker();
        var map = CreateMap(
            CreateEntry("validate", [], "check", ["check"]),
            CreateEntry("deploy", ["validate"], "deploy_done", ["deploy_done"]),
            CreateEntry("release", ["deploy"], null, ["release_exec"]));
        var client = ToolLoop(ModelCalling("deploy_done"), map, tracker);

        // Act
        await RunAsync(client, streaming, OptionsWith(runs, "check", "deploy_done", "release_exec"));

        // Assert
        Assert.False(tracker.IsCompleted("conv1", "deploy"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetResponseAsync_CompletionToolRuns_UnlocksTheDependentSkillInTheSameTurn(bool streaming)
    {
        // Arrange
        var runs = new List<string>();
        var model = ModelCalling("check", "deploy_exec");
        var client = ToolLoop(model, ValidateThenDeploy(), new InMemorySkillCompletionTracker());

        // Act
        await RunAsync(client, streaming, OptionsWith(runs, "check", "deploy_exec"));

        // Assert
        Assert.Equal(["check", "deploy_exec"], runs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetResponseAsync_CompletionToolCalledButNotRun_DoesNotMarkTheSkillComplete(bool streaming)
    {
        // Arrange: one round of tools, so the loop's last call goes out without tools and it does not run what the
        // model asks for then. The model asks for the completion tool on that call.
        var runs = new List<string>();
        var tracker = new InMemorySkillCompletionTracker();
        var model = ModelCalling("read_docs", "check");
        var client = ToolLoop(model, ValidateThenDeploy(), tracker, maxRounds: 1);

        // Act
        await RunAsync(client, streaming, OptionsWith(runs, "read_docs", "check", "deploy_exec"));

        // Assert
        Assert.False(tracker.IsCompleted("conv1", "validate"));
    }

    [Fact]
    public async Task PassesThroughAllToolsWhenNoPrerequisites()
    {
        var map = CreateMap(
            CreateEntry("skill1", [], null, ["tool1"]),
            CreateEntry("skill2", [], null, ["tool2"]));
        var tracker = new InMemorySkillCompletionTracker();
        var middleware = CreateMiddleware(map, tracker, "conv1");

        var options = new ChatOptions { Tools = [CreateTool("tool1"), CreateTool("tool2")] };
        await middleware.GetResponseAsync([], options);

        Assert.Equal(2, _capturedOptions!.Tools!.Count);
    }

    [Fact]
    public async Task SkillWithoutCompletionTool_IsAlwaysComplete()
    {
        // "auto" has no completion tool -> always complete.
        // "gated" depends on "auto" -> prereq satisfied -> tools available.
        var map = CreateMap(
            CreateEntry("auto", [], null, ["auto_tool"]),
            CreateEntry("gated", ["auto"], null, ["gated_tool"]));
        var tracker = new InMemorySkillCompletionTracker();
        var middleware = CreateMiddleware(map, tracker, "conv1");

        var options = new ChatOptions { Tools = [CreateTool("auto_tool"), CreateTool("gated_tool")] };
        await middleware.GetResponseAsync([], options);

        Assert.Equal(2, _capturedOptions!.Tools!.Count);
    }

    [Fact]
    public async Task TransitivePrerequisites_BlocksUntilAllMet()
    {
        // C requires B, B requires A. Only A is complete.
        var map = CreateMap(
            CreateEntry("a", [], "tool_a", ["tool_a"]),
            CreateEntry("b", ["a"], "tool_b", ["tool_b"]),
            CreateEntry("c", ["b"], null, ["tool_c"]));
        var tracker = new InMemorySkillCompletionTracker();
        tracker.MarkCompleted("conv1", "a");
        var middleware = CreateMiddleware(map, tracker, "conv1");

        var options = new ChatOptions { Tools = [CreateTool("tool_a"), CreateTool("tool_b"), CreateTool("tool_c")] };
        await middleware.GetResponseAsync([], options);

        // tool_a: available (no prereqs on skill "a")
        // tool_b: available (prereq "a" is complete)
        // tool_c: blocked (prereq "b" is NOT complete -- has completion_tool "tool_b" but not marked)
        Assert.Equal(2, _capturedOptions!.Tools!.Count);
        Assert.Contains(_capturedOptions.Tools, t => t.Name == "tool_a");
        Assert.Contains(_capturedOptions.Tools, t => t.Name == "tool_b");
    }

    [Fact]
    public async Task DoesNotMutateOriginalOptions()
    {
        // "validate" has a completion tool so it's gated (not auto-complete).
        // "deploy" depends on "validate" which hasn't been marked -> deploy_exec is blocked.
        // Middleware should clone options to filter, leaving the original untouched.
        var map = CreateMap(
            CreateEntry("validate", [], "check", ["check"]),
            CreateEntry("deploy", ["validate"], null, ["deploy_exec"]));
        var tracker = new InMemorySkillCompletionTracker();
        var middleware = CreateMiddleware(map, tracker, "conv1");

        var originalTools = new List<AITool> { CreateTool("check"), CreateTool("deploy_exec") };
        var options = new ChatOptions { Tools = originalTools };
        await middleware.GetResponseAsync([], options);

        // Original options should still have both tools
        Assert.Equal(2, options.Tools!.Count);
    }

    [Fact]
    public async Task NullOptions_PassesThrough()
    {
        var map = CreateMap(
            CreateEntry("skill", [], null, ["tool"]));
        var tracker = new InMemorySkillCompletionTracker();
        var middleware = CreateMiddleware(map, tracker, "conv1");

        await middleware.GetResponseAsync([], null);

        Assert.Null(_capturedOptions);
    }

    // --- Helpers ---

    /// <summary>A model that asks for the named tools in order, one per call, whether or not it was offered them, then answers.</summary>
    private static FakeChatClient ModelCalling(params string[] toolNames)
    {
        var model = new FakeChatClient().WithDefaultResponse("done");
        for (var i = 0; i < toolNames.Length; i++)
            model.EnqueueResponseWithToolCall(toolNames[i], $"call-{i}");
        return model;
    }

    /// <summary>The conversation after the loop ran the reply's tool call: the call, then its result.</summary>
    private static ChatMessage[] WithResultFor(ChatResponse reply)
    {
        var call = reply.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Single();
        return
        [
            new ChatMessage(ChatRole.Assistant, [call]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "ok")])
        ];
    }

    private static SkillPrerequisiteMap ValidateThenDeploy() => CreateMap(
        CreateEntry("validate", [], "check", ["read_docs", "check"]),
        CreateEntry("deploy", ["validate"], null, ["deploy_exec"]));

    private static ChatOptions OptionsWith(List<string> runs, params string[] toolNames) => new()
    {
        Tools = [.. toolNames.Select(name => (AITool)AIFunctionFactory.Create(
            () => { lock (runs) runs.Add(name); return "ok"; }, name))],
        ToolMode = ChatToolMode.Auto
    };

    /// <summary>
    /// The library's tool loop above the middleware and the guard below it, with the guard's invoker on the loop, as the
    /// agent factory composes them. The factory puts other middlewares between them; none of them changes tools or
    /// calls.
    /// </summary>
    private static IChatClient ToolLoop(
        IChatClient model, SkillPrerequisiteMap map, ISkillCompletionTracker tracker, int maxRounds = 40) =>
        model.AsBuilder()
            .UseFunctionInvocation(configure: c =>
            {
                c.MaximumIterationsPerRequest = maxRounds;
                c.TerminateOnUnknownCalls = true;
                c.FunctionInvoker = OfferedToolsGuardMiddleware.InvokeFunctionAsync;
            })
            .Use(inner => new SkillPrerequisiteMiddleware(
                inner, tracker, map, "conv1", NullLogger<SkillPrerequisiteMiddleware>.Instance))
            .Use(inner => new OfferedToolsGuardMiddleware(inner))
            .Build();

    private static async Task RunAsync(IChatClient client, bool streaming, ChatOptions options)
    {
        ChatMessage[] messages = [new(ChatRole.User, "go")];
        if (!streaming)
        {
            await client.GetResponseAsync(messages, options);
            return;
        }

        await foreach (var _ in client.GetStreamingResponseAsync(messages, options))
        {
        }
    }

    private static SkillPrerequisiteMap CreateMap(params SkillPrerequisiteEntry[] entries)
    {
        var dict = entries.ToDictionary(
            e => e.SkillId,
            e => e,
            StringComparer.OrdinalIgnoreCase);
        return new SkillPrerequisiteMap { Skills = dict };
    }

    private static SkillPrerequisiteEntry CreateEntry(
        string skillId, string[] prerequisites, string? completionTool, string[] toolNames)
    {
        return new SkillPrerequisiteEntry
        {
            SkillId = skillId,
            Prerequisites = prerequisites,
            CompletionTool = completionTool,
            ToolNames = toolNames
        };
    }

    private static AITool CreateTool(string name)
    {
        return AIFunctionFactory.Create(() => "result", name);
    }

    private static ChatResponse CreateEmptyResponse()
    {
        return new ChatResponse([new ChatMessage(ChatRole.Assistant, "OK")]);
    }

    private static ChatResponse CreateResponseWithToolCall(string toolName)
    {
        var message = new ChatMessage(ChatRole.Assistant, [
            new FunctionCallContent(Guid.NewGuid().ToString(), toolName)
        ]);
        return new ChatResponse([message]);
    }

    /// <summary>
    /// Simple test chat client that captures options and returns a configurable response.
    /// </summary>
    private sealed class CapturingChatClient : IChatClient
    {
        private readonly Action<ChatOptions?> _capture;
        private readonly ChatResponse _response;

        public CapturingChatClient(Action<ChatOptions?> capture, ChatResponse response)
        {
            _capture = capture;
            _response = response;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            _capture(options);
            return Task.FromResult(_response);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            _capture(options);
            return AsyncEnumerable.Empty<ChatResponseUpdate>();
        }

        public void Dispose() { }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
    }
}
