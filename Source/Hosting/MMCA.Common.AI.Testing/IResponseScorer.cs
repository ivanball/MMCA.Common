using Microsoft.Extensions.AI;

namespace MMCA.Common.AI.Testing;

/// <summary>
/// Scores one recorded model answer. The deterministic scorers in <see cref="ResponseScorers"/>
/// run offline on every pull request; a model judge is a consumer's own implementation of this
/// interface, kept out of the per-PR gate because it needs a model, a credential and a network.
/// </summary>
public interface IResponseScorer
{
    /// <summary>Gets a short name for the failure report, such as <c>must-include("refund")</c>.</summary>
    string Name { get; }

    /// <summary>Scores one answer.</summary>
    /// <param name="response">The recorded answer.</param>
    /// <param name="cancellationToken">The test's cancellation token.</param>
    /// <returns>Whether the answer passed, with a one-line reason when it did not.</returns>
    ValueTask<ResponseScore> ScoreAsync(ChatResponse response, CancellationToken cancellationToken);
}

/// <summary>The outcome of one <see cref="IResponseScorer"/> on one answer.</summary>
/// <param name="Passed">Whether the answer met the scorer's rule.</param>
/// <param name="Detail">Why it failed, in one line; empty when it passed.</param>
public sealed record ResponseScore(bool Passed, string Detail)
{
    /// <summary>A passing score.</summary>
    public static ResponseScore Pass { get; } = new(Passed: true, Detail: string.Empty);

    /// <summary>A failing score with its reason.</summary>
    /// <param name="detail">Why the answer failed.</param>
    /// <returns>The failing score.</returns>
    public static ResponseScore Fail(string detail) => new(Passed: false, Detail: detail);
}
