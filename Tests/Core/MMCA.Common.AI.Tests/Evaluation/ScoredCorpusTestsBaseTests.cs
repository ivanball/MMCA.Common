using Microsoft.Extensions.AI;
using MMCA.Common.AI.Testing;

namespace MMCA.Common.AI.Tests.Evaluation;

/// <summary>
/// Adversarial coverage for <see cref="ScoredCorpusTestsBase"/> (C4): the pass-rate gate fails below its
/// threshold and passes at it, fails on a corpus that scores nothing, and rejects a threshold outside
/// (0, 1]. The probe subclass is private so xUnit does not collect its inherited fact as a test of its
/// own; its scorers are stubs keyed by case id over the committed reference recordings.
/// </summary>
public sealed class ScoredCorpusTestsBaseTests
{
    private const string Hash = "unused-by-the-scored-gate";

    [Fact]
    public async Task Gate_Passes_WhenThePassRateEqualsTheThreshold()
    {
        var probe = new Probe(FourCases(), minimumPassRate: 0.75, failing: ["d"]);

        var act = probe.Corpus_MeetsItsMinimumPassRate;

        await act.Should().NotThrowAsync("3 of 4 is exactly 75 percent");
    }

    [Fact]
    public async Task Gate_Passes_WhenEveryCasePasses_AtAThresholdOfOne()
    {
        var probe = new Probe(FourCases(), minimumPassRate: 1, failing: []);

        await probe.Invoking(p => p.Corpus_MeetsItsMinimumPassRate()).Should().NotThrowAsync();
    }

    [Fact]
    public async Task Gate_Fails_BelowTheThreshold_NamingEachFailingCaseAndScorer()
    {
        var probe = new Probe(FourCases(), minimumPassRate: 0.76, failing: ["d"]);

        var act = probe.Corpus_MeetsItsMinimumPassRate;

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("3 of 4");
        message.Should().Contain("d (case d)").And.Contain("stub-a: rejected d").And.Contain("stub-b: rejected d");
        message.Should().NotContain("a (case a)", "a passing case is not reported");
    }

    [Fact]
    public async Task Gate_Fails_OnAnEmptyCorpus()
    {
        var probe = new Probe([], minimumPassRate: 0.5, failing: []);

        await probe.Invoking(p => p.Corpus_MeetsItsMinimumPassRate()).Should()
            .ThrowAsync<InvalidOperationException>().WithMessage("*empty*");
    }

    [Fact]
    public async Task Gate_Fails_OnANullCorpus()
    {
        var probe = new Probe(null!, minimumPassRate: 0.5, failing: []);

        await probe.Invoking(p => p.Corpus_MeetsItsMinimumPassRate()).Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Gate_Fails_OnACaseWithNoScorers()
    {
        var probe = new Probe(
            [Case("a")],
            minimumPassRate: 1,
            failing: [],
            unscored: ["a"]);

        var message = (await probe.Invoking(p => p.Corpus_MeetsItsMinimumPassRate()).Should()
            .ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("a: no scorer is declared for this case");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-0.1)]
    [InlineData(1.01)]
    [InlineData(double.NaN)]
    public async Task Gate_RejectsAThresholdOutsideZeroToOne(double threshold)
    {
        var probe = new Probe(FourCases(), minimumPassRate: threshold, failing: []);

        await probe.Invoking(p => p.Corpus_MeetsItsMinimumPassRate()).Should()
            .ThrowAsync<InvalidOperationException>().WithMessage("*MinimumPassRate*");
    }

    private static GoldenReplayCase Case(string id) =>
        new(id, $"case {id}", "Evaluation/Golden/case-plain-text.json", Hash);

    private static List<GoldenReplayCase> FourCases() => [Case("a"), Case("b"), Case("c"), Case("d")];

    private sealed class Probe(
        IEnumerable<GoldenReplayCase> cases,
        double minimumPassRate,
        IReadOnlyCollection<string> failing,
        IReadOnlyCollection<string>? unscored = null) : ScoredCorpusTestsBase
    {
        protected override IEnumerable<GoldenReplayCase> Cases => cases;

        protected override double MinimumPassRate => minimumPassRate;

        protected override IReadOnlyList<IResponseScorer> ScorersFor(GoldenReplayCase testCase) =>
            unscored?.Contains(testCase.Id) == true
                ? []
                : [new StubScorer("stub-a", !failing.Contains(testCase.Id), testCase.Id), new StubScorer("stub-b", !failing.Contains(testCase.Id), testCase.Id)];
    }

    private sealed class StubScorer(string name, bool passes, string caseId) : IResponseScorer
    {
        public string Name => name;

        public ValueTask<ResponseScore> ScoreAsync(ChatResponse response, CancellationToken cancellationToken) =>
            ValueTask.FromResult(passes ? ResponseScore.Pass : ResponseScore.Fail($"rejected {caseId}"));
    }
}
