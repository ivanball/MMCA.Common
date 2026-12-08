using MMCA.Common.AI.Testing;

namespace MMCA.Common.AI.Tests.Evaluation;

/// <summary>
/// The framework's own scored-corpus gate over the same three recordings
/// <see cref="ReferenceGoldenReplayTests"/> replays: where that class proves the reference summarizer
/// handles each recorded answer, this one proves the recorded answers are still good summaries of their
/// inputs. Every recording meets its scorers today, so the threshold is 1.
/// </summary>
public sealed class ReferenceScoredCorpusTests : ScoredCorpusTestsBase
{
    /// <summary>The hash of <c>reference-summarize@1</c>, the contract these cases were recorded against.</summary>
    private const string RecordedAgainst = "5c7c2605ba80e5b17e814078868f210e31f3674e812af61c1df9504569bb8d06";

    /// <inheritdoc />
    protected override IEnumerable<GoldenReplayCase> Cases =>
    [
        new("plain-text", "a one-line answer", "Evaluation/Golden/case-plain-text.json", RecordedAgainst),
        new("with-usage", "an answer whose recording carries both token counts", "Evaluation/Golden/case-with-usage.json", RecordedAgainst),
        new("multiline", "an answer spanning several lines", "Evaluation/Golden/case-multiline.json", RecordedAgainst),
    ];

    /// <inheritdoc />
    protected override double MinimumPassRate => 1.0;

    /// <inheritdoc />
    protected override IReadOnlyList<IResponseScorer> ScorersFor(GoldenReplayCase testCase) => testCase.Id switch
    {
        "plain-text" =>
        [
            ResponseScorers.MustInclude("outbox", "same transaction", "aggregate"),
            ResponseScorers.MustNotInclude("as an AI", "I cannot"),
            ResponseScorers.Length(20, 200),
        ],
        "with-usage" =>
        [
            ResponseScorers.MustInclude("token usage", "prompt name", "version", "hash"),
            ResponseScorers.MustNotInclude("as an AI", "I cannot"),
            ResponseScorers.Length(20, 200),
        ],
        "multiline" =>
        [
            ResponseScorers.MustInclude("recorded once", "no model", "no network"),
            ResponseScorers.MustNotInclude("as an AI", "I cannot"),
            ResponseScorers.Length(40, 400),
        ],
        _ => [],
    };
}
