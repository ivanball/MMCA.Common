using MMCA.Common.Shared.DTOs;

namespace MMCA.Common.Architecture.Tests.ConcurrencyFixtures;

/// <summary>
/// An update request that carries the concurrency token in its body: the rule must flag it wherever
/// the module declares it (Shared, Application or API).
/// </summary>
public sealed record TicketUpdateRequest(string Subject, byte[] RowVersion) : IConcurrencyAware;

/// <summary>An update request with no body token: the rule must pass it.</summary>
public sealed record TicketNoteUpdateRequest(string Note);

/// <summary>A read DTO may expose the token (it renders the ETag): only update requests are judged.</summary>
public sealed record TicketDetail(string Subject, byte[] RowVersion) : IConcurrencyAware;

/// <summary>Stands in for a controller that nests its request records, as an API layer may.</summary>
public static class RoomsControllerFixture
{
    /// <summary>A nested update request carrying the token: the rule must flag it too.</summary>
    public sealed record RoomUpdateRequest(string Name, byte[] RowVersion) : IConcurrencyAware;
}
