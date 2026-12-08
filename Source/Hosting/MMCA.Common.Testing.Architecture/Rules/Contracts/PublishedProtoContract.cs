namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// The gRPC contract at the published ref, as read by
/// <see cref="ArchitectureRules.BuildPublishedProtoContract"/>.
/// </summary>
/// <param name="Ref">The ref that was resolved.</param>
/// <param name="Commit">The merge-base commit the contract was read at, or null when unavailable.</param>
/// <param name="Contract">The published contract lines (empty when unavailable).</param>
/// <param name="UnavailableReason">Why the published contract could not be read, or null.</param>
public sealed record PublishedProtoContract(
    string Ref,
    string? Commit,
    IReadOnlyList<string> Contract,
    string? UnavailableReason)
{
    /// <summary>True when the published contract was read.</summary>
    public bool IsAvailable => UnavailableReason is null;

    /// <summary>An unavailable result carrying its reason.</summary>
    /// <param name="reference">The ref that failed to resolve.</param>
    /// <param name="reason">Why.</param>
    /// <returns>The unavailable result.</returns>
    public static PublishedProtoContract Unavailable(string reference, string reason) =>
        new(reference, Commit: null, Contract: [], UnavailableReason: reason);
}
