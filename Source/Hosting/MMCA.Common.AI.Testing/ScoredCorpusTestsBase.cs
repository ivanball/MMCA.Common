using System.Globalization;
using Xunit;

namespace MMCA.Common.AI.Testing;

/// <summary>
/// The scored-corpus gate: every committed recording in a corpus is scored by the deterministic
/// <see cref="IResponseScorer"/>s declared for its case, offline, and the corpus fails when its pass
/// rate falls below <see cref="MinimumPassRate"/>. Where <see cref="GoldenReplayTestsBase"/> proves the
/// code under test handles each recorded answer, this proves the recorded answers are still good
/// answers, so a re-recording that drifts in quality fails review instead of merging silently.
/// </summary>
/// <remarks>
/// A case passes only when every one of its scorers passes. The report lists every failing case
/// with each failing scorer's reason, not just the first. An empty corpus fails the gate outright.
/// A case with no scorer counts as a failed case (it lowers the pass rate and is listed), so a
/// gate that scores nothing can never pass.
/// </remarks>
public abstract class ScoredCorpusTestsBase
{
    /// <summary>Gets the corpus: the same cases (and recordings) the golden replay gate uses.</summary>
    protected abstract IEnumerable<GoldenReplayCase> Cases { get; }

    /// <summary>
    /// Gets the lowest acceptable share of passing cases, greater than 0 and at most 1. Set it from
    /// the corpus's measured rate, and raise it as the prompt improves.
    /// </summary>
    protected abstract double MinimumPassRate { get; }

    /// <summary>Gets the scorers one case's recorded answer must pass.</summary>
    /// <param name="testCase">The case being scored.</param>
    /// <returns>At least one scorer.</returns>
    protected abstract IReadOnlyList<IResponseScorer> ScorersFor(GoldenReplayCase testCase);

    [Fact]
    public async Task Corpus_MeetsItsMinimumPassRate()
    {
        var threshold = MinimumPassRate;
        if (double.IsNaN(threshold) || threshold <= 0 || threshold > 1)
        {
            throw new InvalidOperationException(
                string.Create(CultureInfo.InvariantCulture, $"MinimumPassRate must be greater than 0 and at most 1; it is {threshold}."));
        }

        List<GoldenReplayCase> cases = Cases is null ? [] : [.. Cases];
        if (cases.Count == 0)
        {
            throw new InvalidOperationException(
                "The scored corpus is empty, so this gate would pass without scoring anything. Declare its cases in Cases.");
        }

        var failures = new List<string>();
        foreach (var testCase in cases)
        {
            var failure = await ScoreCaseAsync(testCase, TestContext.Current.CancellationToken).ConfigureAwait(false);
            if (failure is not null)
            {
                failures.Add(failure);
            }
        }

        var passed = cases.Count - failures.Count;
        var rate = (double)passed / cases.Count;
        if (rate < threshold)
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{passed} of {cases.Count} cases passed ({rate:P1}), below the corpus minimum of {threshold:P1}:{Environment.NewLine}{string.Join(Environment.NewLine, failures)}"));
        }
    }

    private async Task<string?> ScoreCaseAsync(GoldenReplayCase testCase, CancellationToken cancellationToken)
    {
        if (testCase is null)
        {
            return "  - (null case): the corpus holds a null entry.";
        }

        var scorers = ScorersFor(testCase);
        if (scorers is null || scorers.Count == 0)
        {
            return $"  - {testCase.Id}: no scorer is declared for this case.";
        }

        var recorded = RecordedResponses.Read(Path.Combine(AppContext.BaseDirectory, testCase.ResponsePath));
        var reasons = new List<string>();
        foreach (var scorer in scorers)
        {
            var score = await scorer.ScoreAsync(recorded, cancellationToken).ConfigureAwait(false);
            if (!score.Passed)
            {
                reasons.Add($"{scorer.Name}: {score.Detail}");
            }
        }

        return reasons.Count == 0 ? null : $"  - {testCase.Id} ({testCase.Description}): {string.Join("; ", reasons)}";
    }
}
