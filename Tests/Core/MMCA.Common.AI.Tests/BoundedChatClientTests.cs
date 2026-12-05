using System.Text.Json;
using Microsoft.Extensions.AI;
using MMCA.Common.AI.Chat;
using MMCA.Common.AI.Guardrails;
using MMCA.Common.AI.Tests.Fixtures;

namespace MMCA.Common.AI.Tests;

/// <summary>
/// Each bound is asserted from the innermost client's point of view: what the provider was actually
/// asked to do, not what the caller said. A bound that only changes the caller's copy of the options
/// is not a bound.
/// </summary>
public sealed class BoundedChatClientTests
{
    private static readonly IReadOnlyList<ChatMessage> Prompt = [new(ChatRole.User, "score this")];

    /// <summary>A user prompt the four-characters-per-token estimate reads as <paramref name="tokens"/> tokens.</summary>
    private static List<ChatMessage> PromptOf(int tokens) => [new(ChatRole.User, new string('x', tokens * 4))];

    private static AiSettings Settings(
        int maxOutputTokens = 256,
        bool allowTools = false,
        int? budget = null,
        TimeSpan? timeout = null) =>
        new()
        {
            Enabled = true,
            Model = "claude-haiku-4-5",
            ApiKey = "key",
            MaxOutputTokens = maxOutputTokens,
            AllowTools = allowTools,
            PerCallInputTokenBudget = budget,
            Timeout = timeout ?? TimeSpan.FromSeconds(30),
        };

    [Fact]
    public async Task GetResponseAsync_ClampsAnOverAmbitiousOutputCeiling()
    {
        using var inner = new StubChatClient();
        using var client = new BoundedChatClient(inner, Settings(maxOutputTokens: 256));

        await client.GetResponseAsync(Prompt, new ChatOptions { MaxOutputTokens = 100_000 }, TestContext.Current.CancellationToken);

        inner.LastOptions!.MaxOutputTokens.Should().Be(256);
    }

    [Fact]
    public async Task GetResponseAsync_KeepsACallersSmallerCeiling()
    {
        using var inner = new StubChatClient();
        using var client = new BoundedChatClient(inner, Settings(maxOutputTokens: 256));

        await client.GetResponseAsync(Prompt, new ChatOptions { MaxOutputTokens = 32 }, TestContext.Current.CancellationToken);

        inner.LastOptions!.MaxOutputTokens.Should().Be(32);
    }

    [Fact]
    public async Task GetResponseAsync_AppliesTheCeilingWhenTheCallerAsksForNothing()
    {
        using var inner = new StubChatClient();
        using var client = new BoundedChatClient(inner, Settings(maxOutputTokens: 256));

        await client.GetResponseAsync(Prompt, options: null, TestContext.Current.CancellationToken);

        inner.LastOptions!.MaxOutputTokens.Should().Be(256);
    }

    [Fact]
    public async Task GetResponseAsync_DoesNotMutateTheCallersOptions()
    {
        using var inner = new StubChatClient();
        using var client = new BoundedChatClient(inner, Settings(maxOutputTokens: 256));
        var callerOptions = new ChatOptions { MaxOutputTokens = 100_000 };

        await client.GetResponseAsync(Prompt, callerOptions, TestContext.Current.CancellationToken);

        callerOptions.MaxOutputTokens.Should().Be(100_000);
        inner.LastOptions.Should().NotBeSameAs(callerOptions);
    }

    [Fact]
    public async Task GetResponseAsync_StripsToolsWhenToolUseIsNotAllowed()
    {
        using var inner = new StubChatClient();
        using var client = new BoundedChatClient(inner, Settings(allowTools: false));
        var options = new ChatOptions
        {
            Tools = [AIFunctionFactory.Create(() => 42, "answer")],
            ToolMode = ChatToolMode.RequireAny,
        };

        await client.GetResponseAsync(Prompt, options, TestContext.Current.CancellationToken);

        inner.LastOptions!.Tools.Should().BeNull();
        inner.LastOptions.ToolMode.Should().BeNull();
        options.Tools.Should().HaveCount(1, because: "the caller's own options are never mutated");
    }

    // L146: a RequireSpecific mode naming a tool the filter stripped would be rejected by the
    // provider, so it falls back to auto exactly like the no-tools branch.
    [Fact]
    public async Task GetResponseAsync_ClearsARequireSpecificModeWhenThatToolIsStripped()
    {
        using var inner = new StubChatClient();
        using var client = new BoundedChatClient(inner, Settings(allowTools: true), [new StubToolPolicy()]);
        var options = new ChatOptions
        {
            Tools = [new StubTool("answer"), new StubTool("send_email", consequential: true)],
            ToolMode = ChatToolMode.RequireSpecific("send_email"),
        };

        await client.GetResponseAsync(Prompt, options, TestContext.Current.CancellationToken);

        inner.LastOptions!.Tools.Should().ContainSingle().Which.Name.Should().Be("answer");
        inner.LastOptions.ToolMode.Should().BeNull();
    }

    [Fact]
    public async Task GetResponseAsync_KeepsARequireSpecificModeWhenThatToolIsOffered()
    {
        using var inner = new StubChatClient();
        using var client = new BoundedChatClient(inner, Settings(allowTools: true), [new StubToolPolicy()]);
        var options = new ChatOptions
        {
            Tools = [new StubTool("answer"), new StubTool("send_email", consequential: true)],
            ToolMode = ChatToolMode.RequireSpecific("answer"),
        };

        await client.GetResponseAsync(Prompt, options, TestContext.Current.CancellationToken);

        inner.LastOptions!.ToolMode.Should().BeOfType<RequiredChatToolMode>()
            .Which.RequiredFunctionName.Should().Be("answer");
    }

    [Fact]
    public async Task GetResponseAsync_KeepsToolsWhenToolUseIsAllowed()
    {
        using var inner = new StubChatClient();

        // An allowing policy, because the switch alone is no longer enough: with none registered the
        // layer fails closed (Guardrails/ToolPolicyTests pins that half).
        using var client = new BoundedChatClient(inner, Settings(allowTools: true), [new StubToolPolicy()]);
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create(() => 42, "answer")] };

        await client.GetResponseAsync(Prompt, options, TestContext.Current.CancellationToken);

        inner.LastOptions!.Tools.Should().HaveCount(1);
    }

    [Fact]
    public async Task GetResponseAsync_TimesOutOnItsOwnBudget()
    {
        using var inner = new StubChatClient(respond: async (_, _, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
            return new ChatResponse();
        });
        using var client = new BoundedChatClient(inner, Settings(timeout: TimeSpan.FromMilliseconds(50)));

        var act = async () => await client.GetResponseAsync(Prompt, options: null, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task GetResponseAsync_RefusesARequestOverTheInputBudget()
    {
        using var inner = new StubChatClient();
        using var client = new BoundedChatClient(inner, Settings(budget: 1_000));

        var act = async () => await client.GetResponseAsync(PromptOf(5_000), options: null, TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*PerCallInputTokenBudget*");
        inner.CallCount.Should().Be(0, because: "a refused request must never reach the provider");
    }

    [Fact]
    public async Task GetResponseAsync_AllowsARequestInsideTheInputBudget()
    {
        using var inner = new StubChatClient();
        using var client = new BoundedChatClient(inner, Settings(budget: 1_000));

        await client.GetResponseAsync(PromptOf(10), options: null, TestContext.Current.CancellationToken);

        inner.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task GetResponseAsync_SkipsTheBudgetCheckWhenNoBudgetIsConfigured()
    {
        using var inner = new StubChatClient();
        using var client = new BoundedChatClient(inner, Settings(budget: null));

        await client.GetResponseAsync(PromptOf(1_000_000), options: null, TestContext.Current.CancellationToken);

        inner.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_ClampsAndStripsTheSameWay()
    {
        using var inner = new StubChatClient(updates: [new ChatResponseUpdate(ChatRole.Assistant, "ok")]);
        using var client = new BoundedChatClient(inner, Settings(maxOutputTokens: 256));
        var options = new ChatOptions
        {
            MaxOutputTokens = 100_000,
            Tools = [AIFunctionFactory.Create(() => 42, "answer")],
        };

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(Prompt, options, TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        updates.Should().ContainSingle();
        inner.LastOptions!.MaxOutputTokens.Should().Be(256);
        inner.LastOptions.Tools.Should().BeNull();
    }

    [Fact]
    public async Task GetStreamingResponseAsync_RefusesOverBudgetBeforeEnumerationStarts()
    {
        using var inner = new StubChatClient();
        using var client = new BoundedChatClient(inner, Settings(budget: 1_000));

        var act = () => client.GetStreamingResponseAsync(PromptOf(5_000), options: null, TestContext.Current.CancellationToken);

        act.Should().Throw<InvalidOperationException>();
        await Task.CompletedTask;
    }

    [Fact]
    public void EstimateInputTokens_FallsBackToFourCharactersPerToken()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, new string('x', 40)) };

        BoundedChatClient.EstimateInputTokens(messages, options: null).Should().Be(10);
    }

    [Fact]
    public void EstimateInputTokens_CountsTheInstructionsToo()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, new string('x', 40)) };
        var options = new ChatOptions { Instructions = new string('y', 40) };

        BoundedChatClient.EstimateInputTokens(messages, options).Should().Be(20);
    }

    // AI-2: a tool result is input like any other, and with tools on it is usually the largest part
    // of the request. Each content kind below carries exactly 40 characters on the wire.
    [Theory]
    [InlineData("tool result as a string")]
    [InlineData("tool result as JSON")]
    [InlineData("tool result as an object")]
    [InlineData("tool-call arguments")]
    [InlineData("reasoning text")]
    public void EstimateInputTokens_CountsNonTextContent(string kind)
    {
        AIContent content = kind switch
        {
            "tool result as a string" => new FunctionResultContent("call-1", new string('r', 40)),
            "tool result as JSON" => new FunctionResultContent("call-2", JsonElement.Parse($"\"{new string('j', 38)}\"")),
            "tool result as an object" => new FunctionResultContent("call-3", new ToolPayload(new string('o', 28))),
            "tool-call arguments" => new FunctionCallContent("call-4", "lookup", new Dictionary<string, object?> { ["q"] = new string('a', 32) }),
            _ => new TextReasoningContent(new string('t', 40)),
        };
        var messages = new List<ChatMessage> { new(ChatRole.Tool, [content]) };

        BoundedChatClient.EstimateInputTokens(messages, options: null).Should().Be(10, because: $"{kind} is sent to the provider");
    }

    [Fact]
    public void EstimateInputTokens_FallsBackToToStringForAResultThatDoesNotSerialize()
    {
        var messages = new List<ChatMessage> { new(ChatRole.Tool, [new FunctionResultContent("call-1", new UnserializablePayload())]) };

        BoundedChatClient.EstimateInputTokens(messages, options: null).Should().Be(10);
    }

    [Fact]
    public async Task GetResponseAsync_RefusesAToolResultOverTheInputBudget()
    {
        using var inner = new StubChatClient();
        using var client = new BoundedChatClient(inner, Settings(budget: 1_000));
        List<ChatMessage> messages =
        [
            new(ChatRole.User, "summarize the record"),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", new string('r', 5_000 * 4))]),
        ];

        var act = async () => await client.GetResponseAsync(messages, options: null, TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*PerCallInputTokenBudget*");
        inner.CallCount.Should().Be(0, because: "a large tool payload counts against the budget like typed text");
    }

    /// <summary>Serializes as <c>{"Value":"..."}</c>: 12 characters of JSON around the value.</summary>
    public sealed record ToolPayload(string Value);

    /// <summary>A result whose property throws on read, so serialization fails; its ToString is 40 characters.</summary>
    public sealed class UnserializablePayload
    {
        public string Value => throw new NotSupportedException("not serializable");

        public override string ToString() => new('u', 40);
    }

    [Fact]
    public async Task GetResponseAsync_SendsThePinnedModelByName()
    {
        using var inner = new StubChatClient();
        using var client = new BoundedChatClient(inner, Settings());

        await client.GetResponseAsync(Prompt, new ChatOptions(), TestContext.Current.CancellationToken);

        inner.LastOptions!.ModelId.Should().Be("claude-haiku-4-5",
            because: "every adapter is asked for the pinned model explicitly, whether or not it honors a per-request override");
    }

    [Fact]
    public async Task GetResponseAsync_AcceptsARequestNamingThePinnedModel()
    {
        using var inner = new StubChatClient();
        using var client = new BoundedChatClient(inner, Settings());
        var options = new PromptContract("session-scoring", "3", "claude-haiku-4-5", "be terse").ToChatOptions();

        await client.GetResponseAsync(Prompt, options, TestContext.Current.CancellationToken);

        inner.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task GetResponseAsync_RefusesARequestNamingAnotherModel()
    {
        using var inner = new StubChatClient();
        using var client = new BoundedChatClient(inner, Settings());
        var options = new PromptContract("session-scoring", "3", "gpt-5", "be terse").ToChatOptions();

        var act = () => client.GetResponseAsync(Prompt, options, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*'gpt-5'*")
            .WithMessage("*Ai:Model*")
            .WithMessage("*'claude-haiku-4-5'*");
        inner.CallCount.Should().Be(0, "a model mismatch is refused before the provider is called");
    }

    [Fact]
    public void GetStreamingResponseAsync_RefusesARequestNamingAnotherModelEagerly()
    {
        using var inner = new StubChatClient();
        using var client = new BoundedChatClient(inner, Settings());
        var options = new PromptContract("session-scoring", "3", "gpt-5", "be terse").ToChatOptions();

        var act = () => client.GetStreamingResponseAsync(Prompt, options, TestContext.Current.CancellationToken);

        act.Should().Throw<InvalidOperationException>("the refusal happens when the request is made, not when the stream is read");
    }

    [Fact]
    public async Task GetResponseAsync_WithNoPinnedModel_LeavesTheRequestsModelAlone()
    {
        using var inner = new StubChatClient();
        var settings = new AiSettings { Enabled = true, Provider = "Stub", ApiKey = "key", MaxOutputTokens = 256 };
        using var client = new BoundedChatClient(inner, settings);

        await client.GetResponseAsync(Prompt, new ChatOptions { ModelId = "anything" }, TestContext.Current.CancellationToken);

        inner.LastOptions!.ModelId.Should().Be("anything");
    }

    // G27-3: the governance decides what is OFFERED; these pin that a call for anything else is
    // refused before a function-invocation layer around the governed client can execute it.
    [Fact]
    public async Task GetResponseAsync_RefusesACallToAToolTheFilterStripped()
    {
        using var inner = new StubChatClient(ToolCallResponse("send_email"));
        using var client = new BoundedChatClient(inner, Settings(allowTools: true), [new StubToolPolicy()]);
        var options = new ChatOptions { Tools = [new StubTool("answer"), new StubTool("send_email", consequential: true)] };

        var act = () => client.GetResponseAsync(Prompt, options, TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<ChatGuardrailException>()).WithMessage("*'send_email'*did not offer*");
    }

    [Fact]
    public async Task GetResponseAsync_RefusesEveryToolCallWhileToolUseIsNotAllowed()
    {
        using var inner = new StubChatClient(ToolCallResponse("answer"));
        using var client = new BoundedChatClient(inner, Settings(allowTools: false));
        var options = new ChatOptions { Tools = [new StubTool("answer")] };

        var act = () => client.GetResponseAsync(Prompt, options, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ChatGuardrailException>();
    }

    [Fact]
    public async Task GetResponseAsync_ReturnsACallToAnOfferedTool()
    {
        using var inner = new StubChatClient(ToolCallResponse("answer"));
        using var client = new BoundedChatClient(inner, Settings(allowTools: true), [new StubToolPolicy()]);
        var options = new ChatOptions { Tools = [new StubTool("answer")] };

        var response = await client.GetResponseAsync(Prompt, options, TestContext.Current.CancellationToken);

        response.Messages.SelectMany(static message => message.Contents).OfType<FunctionCallContent>()
            .Should().ContainSingle().Which.Name.Should().Be("answer");
    }

    [Fact]
    public async Task GetStreamingResponseAsync_RefusesAtTheUpdateCarryingAnUnofferedToolCall()
    {
        using var inner = new StubChatClient(updates:
        [
            new ChatResponseUpdate(ChatRole.Assistant, "thinking"),
            new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("call-1", "send_email")]),
        ]);
        using var client = new BoundedChatClient(inner, Settings(allowTools: true), [new StubToolPolicy(ToolAuthorization.Denied)]);
        var options = new ChatOptions { Tools = [new StubTool("send_email")] };
        var received = new List<ChatResponseUpdate>();

        var act = async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync(Prompt, options, TestContext.Current.CancellationToken))
            {
                received.Add(update);
            }
        };

        await act.Should().ThrowAsync<ChatGuardrailException>();
        received.Should().ContainSingle("the updates before the offending one were already released")
            .Which.Text.Should().Be("thinking");
    }

    // The verifier's runtime check: a host that wraps the governed client in Microsoft.Extensions.AI's
    // own FunctionInvokingChatClient hands it the CALLER's options, tools the policy denied included.
    // The invoker must never run the denied tool, whatever the model answers.
    [Fact]
    public async Task AFunctionInvokingClientAroundTheGovernedClient_NeverRunsAToolThePolicyDenied()
    {
        var invocations = 0;
        var sendEmail = AIFunctionFactory.Create(
            () =>
            {
                invocations++;
                return "sent";
            },
            "send_email");
        using var inner = new StubChatClient(ToolCallResponse("send_email"));
        using var governed = new BoundedChatClient(inner, Settings(allowTools: true), [new StubToolPolicy(ToolAuthorization.Denied)]);
        using var invoking = new FunctionInvokingChatClient(governed);

        var act = () => invoking.GetResponseAsync(Prompt, new ChatOptions { Tools = [sendEmail] }, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ChatGuardrailException>();
        invocations.Should().Be(0);
        inner.LastOptions!.Tools.Should().BeNull("the policy denied the only tool, so none was offered");
    }

    private static ChatResponse ToolCallResponse(string toolName) =>
        new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", toolName)]));
}
