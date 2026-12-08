using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using MMCA.Common.AI.Chat;
using MMCA.Common.AI.Guardrails;
using MMCA.Common.AI.Tests.Fixtures;

namespace MMCA.Common.AI.Tests.Guardrails;

/// <summary>
/// The streamed path holds the last N characters back and inspects each fragment joined to that
/// tail, so a blocked response pattern split across two updates is still caught, at a latency of N
/// characters rather than the whole answer.
/// </summary>
public sealed class StreamedHoldBackTests
{
    private static readonly IReadOnlyList<ChatMessage> Prompt = [new(ChatRole.User, "where does it run?")];

    [Fact]
    public async Task APatternSplitAcrossTwoUpdates_IsCaught_AndNothingHeldIsReleased()
    {
        var guardrail = Guardrail(new ContentPolicySettings { BlockedResponsePatterns = [@"srv-\d+\.internal"] });
        using var inner = new StubChatClient(updates:
        [
            new ChatResponseUpdate(ChatRole.Assistant, "the host is srv-"),
            new ChatResponseUpdate(ChatRole.Assistant, "01.internal and it is up"),
        ]);
        using var client = new GuardrailChatClient(inner, [guardrail]);

        var seen = new List<string>();
        var act = async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync(Prompt, options: null, TestContext.Current.CancellationToken))
            {
                seen.Add(update.Text);
            }
        };

        (await act.Should().ThrowAsync<ChatGuardrailException>())
            .WithMessage("*BlockedResponsePatterns[0]*");
        seen.Should().BeEmpty("the first fragment was still inside the hold-back window when the second completed the match");
    }

    [Fact]
    // The documented limit: a match longer than the window can straddle text already released, so
    // the joined inspection never sees it whole and the stream completes.
    public async Task APatternLongerThanTheWindow_SplitAcrossUpdates_IsNotCaught()
    {
        var guardrail = Guardrail(new ContentPolicySettings
        {
            BlockedResponsePatterns = ["project-bluebird-confidential"],
            StreamedHoldBackCharacters = 8,
        });
        using var inner = new StubChatClient(updates:
        [
            new ChatResponseUpdate(ChatRole.Assistant, "codename project-bluebird"),
            new ChatResponseUpdate(ChatRole.Assistant, "-confidential ships soon"),
        ]);
        using var client = new GuardrailChatClient(inner, [guardrail]);

        var seen = new List<string>();
        await foreach (var update in client.GetStreamingResponseAsync(Prompt, options: null, TestContext.Current.CancellationToken))
        {
            seen.Add(update.Text);
        }

        seen.Should().Equal("codename project-bluebird", "-confidential ships soon");
    }

    [Fact]
    public async Task UpdatesLeaveTheWindowInOrder_AsTheSameInstances()
    {
        var guardrail = Guardrail(new ContentPolicySettings
        {
            BlockedResponsePatterns = ["never-say-this"],
            StreamedHoldBackCharacters = 4,
        });
        ChatResponseUpdate[] updates =
        [
            new(ChatRole.Assistant, "alpha "),
            new(ChatRole.Assistant, "beta "),
            new(ChatRole.Assistant, "gamma"),
        ];
        using var inner = new StubChatClient(updates: updates);
        using var client = new GuardrailChatClient(inner, [guardrail]);

        var seen = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(Prompt, options: null, TestContext.Current.CancellationToken))
        {
            seen.Add(update);
        }

        seen.Should().HaveCount(3);
        seen.Should().ContainInOrder(updates);
        seen[0].Should().BeSameAs(updates[0]);
    }

    [Fact]
    public void TheWindow_IsZeroWithNoResponsePatterns_AndTheSettingOtherwise()
    {
        Guardrail().StreamedHoldBackCharacters.Should().Be(0, "with no response pattern there is nothing to hold text back for");
        Guardrail(new ContentPolicySettings { BlockedResponsePatterns = ["x"] })
            .StreamedHoldBackCharacters.Should().Be(ContentPolicySettings.DefaultStreamedHoldBackCharacters);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(ContentPolicySettings.MaxStreamedHoldBackCharacters + 1)]
    public void AnOutOfRangeWindow_FailsValidation(int characters)
    {
        var settings = new ContentPolicySettings { StreamedHoldBackCharacters = characters };
        var results = new List<System.ComponentModel.DataAnnotations.ValidationResult>();

        var valid = System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
            settings,
            new System.ComponentModel.DataAnnotations.ValidationContext(settings),
            results,
            validateAllProperties: true);

        valid.Should().BeFalse();
        results.Should().Contain(result => result.MemberNames.Contains(nameof(ContentPolicySettings.StreamedHoldBackCharacters)));
    }

    private static ContentPolicyGuardrail Guardrail(ContentPolicySettings? settings = null) =>
        new(Options.Create(settings ?? new ContentPolicySettings()));
}
