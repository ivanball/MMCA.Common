using System.Text.Json;
using Microsoft.Extensions.AI;
using MMCA.Common.AI.Testing;

namespace MMCA.Common.AI.Tests.Evaluation;

/// <summary>
/// The deterministic response scorers (C4): each rule's pass and fail case, the failure detail it
/// reports, and the argument guards that keep a scorer from passing vacuously.
/// </summary>
public sealed class ResponseScorersTests
{
    // ---- MustInclude ----
    [Fact]
    public async Task MustInclude_Passes_WhenEveryFragmentIsPresent_IgnoringCase()
    {
        var score = await ScoreAsync(ResponseScorers.MustInclude("OUTBOX", "transaction"), "The outbox writes in the same Transaction.");

        score.Should().Be(ResponseScore.Pass);
    }

    [Fact]
    public async Task MustInclude_Fails_NamingTheMissingFragments()
    {
        var score = await ScoreAsync(ResponseScorers.MustInclude("outbox", "inbox", "saga"), "The outbox only.");

        score.Passed.Should().BeFalse();
        score.Detail.Should().Contain("\"inbox\"").And.Contain("\"saga\"").And.NotContain("\"outbox\"");
    }

    [Fact]
    public void MustInclude_HasANameForTheReport() =>
        ResponseScorers.MustInclude("refund").Name.Should().Be("must-include(\"refund\")");

    // ---- MustNotInclude ----
    [Fact]
    public async Task MustNotInclude_Passes_WhenNoFragmentIsPresent()
    {
        var score = await ScoreAsync(ResponseScorers.MustNotInclude("as an AI", "I cannot"), "Here is the summary.");

        score.Should().Be(ResponseScore.Pass);
    }

    [Fact]
    public async Task MustNotInclude_Fails_NamingThePresentFragments_IgnoringCase()
    {
        var score = await ScoreAsync(ResponseScorers.MustNotInclude("as an ai", "sorry"), "As an AI, I summarize.");

        score.Passed.Should().BeFalse();
        score.Detail.Should().Contain("\"as an ai\"").And.NotContain("sorry");
    }

    [Fact]
    public void FragmentScorers_RejectNoFragmentsOrAnEmptyOne()
    {
        ((Action)(() => ResponseScorers.MustInclude())).Should().Throw<ArgumentException>();
        ((Action)(() => ResponseScorers.MustInclude("a", string.Empty))).Should().Throw<ArgumentException>();
        ((Action)(() => ResponseScorers.MustNotInclude())).Should().Throw<ArgumentException>();
        ((Action)(() => ResponseScorers.MustNotInclude(null!))).Should().Throw<ArgumentException>();
    }

    // ---- Length ----
    [Theory]
    [InlineData("abc", 3, 5)]
    [InlineData("abcde", 3, 5)]
    [InlineData("", 0, 0)]
    public async Task Length_Passes_WithinTheInclusiveBounds(string text, int minimum, int maximum)
    {
        var score = await ScoreAsync(ResponseScorers.Length(minimum, maximum), text);

        score.Should().Be(ResponseScore.Pass);
    }

    [Theory]
    [InlineData("ab", 3, 5)]
    [InlineData("abcdef", 3, 5)]
    public async Task Length_Fails_OutsideTheBounds_ReportingTheLength(string text, int minimum, int maximum)
    {
        var score = await ScoreAsync(ResponseScorers.Length(minimum, maximum), text);

        score.Passed.Should().BeFalse();
        score.Detail.Should().Be($"length {text.Length}");
    }

    [Fact]
    public void Length_RejectsANegativeMinimumOrAMaximumBelowIt()
    {
        ((Action)(() => ResponseScorers.Length(-1, 5))).Should().Throw<ArgumentOutOfRangeException>();
        ((Action)(() => ResponseScorers.Length(5, 4))).Should().Throw<ArgumentOutOfRangeException>();
    }

    // ---- JsonShape ----
    [Fact]
    public async Task JsonShape_Passes_OnAMatchingObject()
    {
        var score = await ScoreAsync(Shape(), "{\"title\":\"Refund\",\"score\":4,\"tags\":[],\"approved\":true}");

        score.Should().Be(ResponseScore.Pass);
    }

    [Fact]
    public async Task JsonShape_Passes_InsideAMarkdownCodeFence()
    {
        var score = await ScoreAsync(Shape(), "```json\n{\"title\":\"Refund\",\"score\":4,\"tags\":[\"a\"],\"approved\":false}\n```");

        score.Should().Be(ResponseScore.Pass);
    }

    [Fact]
    public async Task JsonShape_MatchesEitherBoolean_ForTheTrueKind()
    {
        var shape = ResponseScorers.JsonShape(new Dictionary<string, JsonValueKind>(StringComparer.Ordinal) { ["approved"] = JsonValueKind.True });

        (await ScoreAsync(shape, "{\"approved\":true}")).Passed.Should().BeTrue();
        (await ScoreAsync(shape, "{\"approved\":false}")).Passed.Should().BeTrue();
        (await ScoreAsync(shape, "{\"approved\":\"yes\"}")).Passed.Should().BeFalse();
    }

    [Fact]
    public async Task JsonShape_Fails_OnAMissingProperty()
    {
        var score = await ScoreAsync(Shape(), "{\"title\":\"Refund\",\"score\":4,\"tags\":[]}");

        score.Passed.Should().BeFalse();
        score.Detail.Should().Contain("approved is missing");
    }

    [Fact]
    public async Task JsonShape_Fails_OnTheWrongKind()
    {
        var score = await ScoreAsync(Shape(), "{\"title\":\"Refund\",\"score\":\"four\",\"tags\":[],\"approved\":true}");

        score.Passed.Should().BeFalse();
        score.Detail.Should().Contain("score is String, not Number");
    }

    [Fact]
    public async Task JsonShape_ReportsEveryProblem()
    {
        var score = await ScoreAsync(Shape(), "{\"title\":7,\"tags\":{}}");

        score.Passed.Should().BeFalse();
        score.Detail.Should().Contain("title is Number, not String")
            .And.Contain("score is missing")
            .And.Contain("tags is Object, not Array")
            .And.Contain("approved is missing");
    }

    [Fact]
    public async Task JsonShape_Fails_OnText()
    {
        var score = await ScoreAsync(Shape(), "Sure! Here is the JSON you asked for.");

        score.Passed.Should().BeFalse();
        score.Detail.Should().StartWith("not JSON");
    }

    [Fact]
    public async Task JsonShape_Fails_OnANonObjectRoot()
    {
        var score = await ScoreAsync(Shape(), "[{\"title\":\"Refund\"}]");

        score.Passed.Should().BeFalse();
        score.Detail.Should().Contain("root is Array");
    }

    [Fact]
    public void JsonShape_RejectsNoProperties()
    {
        ((Action)(() => ResponseScorers.JsonShape(new Dictionary<string, JsonValueKind>(StringComparer.Ordinal)))).Should().Throw<ArgumentException>();
        ((Action)(() => ResponseScorers.JsonShape(null!))).Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task AScorer_RejectsANullResponse()
    {
        var act = async () => await ResponseScorers.MustInclude("a").ScoreAsync(null!, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    private static IResponseScorer Shape() => ResponseScorers.JsonShape(new Dictionary<string, JsonValueKind>(StringComparer.Ordinal)
    {
        ["title"] = JsonValueKind.String,
        ["score"] = JsonValueKind.Number,
        ["tags"] = JsonValueKind.Array,
        ["approved"] = JsonValueKind.True,
    });

    private static async Task<ResponseScore> ScoreAsync(IResponseScorer scorer, string text) =>
        await scorer.ScoreAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)), TestContext.Current.CancellationToken);
}
