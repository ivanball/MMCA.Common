using System.Runtime.CompilerServices;
using System.Text.Json;
using AwesomeAssertions;
using MMCA.Common.UI.Services.Offline;

namespace MMCA.Common.UI.Tests.Services.Offline;

/// <summary>
/// Pins the stored shape of <see cref="PendingWrite"/> (UI-308). The queue lives on the device as JSON,
/// written with the default <see cref="JsonSerializer"/> options both local stores use, and a stored
/// queue that no longer deserializes is read as empty and then overwritten by the next enqueue, which
/// silently loses the user's unsent writes. The documents below are what this release writes; they must
/// keep deserializing after every later change to the record. If one of these tests fails, the change
/// broke stored queues: make the new member optional instead (the rule in the type's remarks). Never
/// edit the golden documents to make a change pass.
/// </summary>
public sealed class PendingWriteSchemaTests
{
    // Every member the record had when the rule was written, in the store's (default options) shape.
    private const string GoldenFullQueue =
        """
        [{"Id":"3f2504e0-4f89-41d3-9a0c-0305e82c3301","Kind":"Tests.Widget.Create.v1","IdempotencyKey":"0f8fad5bd9cb469fa16570867728950e","BasedOnRowVersion":"AAAAAAAAB9E=","PayloadJson":"{\"widgetId\":1,\"note\":\"a\"}","CoalesceKey":"widget:7:1","UserScope":"7","EnqueuedOn":"2026-11-11T09:00:00+00:00","Attempts":2}]
        """;

    // Only the required members: the smallest entry an earlier release could have written.
    private const string GoldenMinimalQueue =
        """
        [{"Id":"3f2504e0-4f89-41d3-9a0c-0305e82c3302","Kind":"Tests.Widget.Delete.v1","IdempotencyKey":"9a8b7c6d5e4f40312a1b0c9d8e7f6a5b","PayloadJson":"null","EnqueuedOn":"2026-11-11T09:05:00+00:00"}]
        """;

    [Fact]
    public void TheGoldenFullQueue_StillDeserializes_WithEveryValue()
    {
        var queue = JsonSerializer.Deserialize<List<PendingWrite>>(GoldenFullQueue);

        var write = queue.Should().ContainSingle().Subject;
        write.Id.ToString("D", System.Globalization.CultureInfo.InvariantCulture).Should().Be("3f2504e0-4f89-41d3-9a0c-0305e82c3301");
        write.Kind.Should().Be("Tests.Widget.Create.v1");
        write.IdempotencyKey.Should().Be("0f8fad5bd9cb469fa16570867728950e");
        write.BasedOnRowVersion.Should().Equal(0, 0, 0, 0, 0, 0, 7, 209);
        write.PayloadJson.Should().Be("{\"widgetId\":1,\"note\":\"a\"}");
        write.CoalesceKey.Should().Be("widget:7:1");
        write.UserScope.Should().Be("7");
        write.EnqueuedOn.Should().Be(new DateTimeOffset(2026, 11, 11, 9, 0, 0, TimeSpan.Zero));
        write.Attempts.Should().Be(2);
    }

    [Fact]
    public void TheGoldenMinimalQueue_StillDeserializes_WithTheOptionalMembersAbsent()
    {
        var queue = JsonSerializer.Deserialize<List<PendingWrite>>(GoldenMinimalQueue);

        var write = queue.Should().ContainSingle().Subject;
        write.Id.ToString("D", System.Globalization.CultureInfo.InvariantCulture).Should().Be("3f2504e0-4f89-41d3-9a0c-0305e82c3302");
        write.Kind.Should().Be("Tests.Widget.Delete.v1");
        write.BasedOnRowVersion.Should().BeNull();
        write.CoalesceKey.Should().BeNull();
        write.UserScope.Should().BeNull();
        write.Attempts.Should().Be(0);
    }

    // The deserialization above already fails on a new required member; this names the rule.
    [Fact]
    public void TheRequiredMembers_AreExactlyTheOnesTheGoldenMinimalQueueCarries()
    {
        var required = typeof(PendingWrite).GetProperties()
            .Where(p => p.IsDefined(typeof(RequiredMemberAttribute), inherit: false))
            .Select(p => p.Name);

        required.Should().BeEquivalentTo(
            ["Id", "Kind", "IdempotencyKey", "PayloadJson", "EnqueuedOn"],
            "a new PendingWrite member must be optional, or a queue stored by an earlier release stops reading");
    }

    [Fact]
    public void TodaysShape_RoundTripsThroughTheStoreOptions()
    {
        var original = JsonSerializer.Deserialize<List<PendingWrite>>(GoldenFullQueue)!;

        var roundTripped = JsonSerializer.Deserialize<List<PendingWrite>>(JsonSerializer.Serialize(original));

        roundTripped.Should().ContainSingle().Which.Should().BeEquivalentTo(original[0]);
    }
}
