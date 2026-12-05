using AwesomeAssertions;
using MMCA.Common.UI.Pages.Common;
using MMCA.Common.UI.Services.Capabilities.DeviceStatus;
using MMCA.Common.UI.Services.Capabilities.DeviceStorage;
using MMCA.Common.UI.Tests.Infrastructure;

namespace MMCA.Common.UI.Tests.Pages.Common;

/// <summary>
/// Unit tests for <see cref="OfflineFirstPageSnapshot{TItem}"/>: the last-known-good first page a
/// list surface falls back to on a dead network (ADR-042). The guard rails matter more than the
/// happy path here: only page 1 is ever remembered or served, an online device never reads the
/// snapshot, and a head with no cache store stays completely inert.
/// </summary>
public sealed class OfflineFirstPageSnapshotTests
{
    private const string CacheKey = "tests.sessions.page1";

    private static readonly IReadOnlyList<string> Page = ["Alpha", "Bravo"];

    [Fact]
    public async Task WhenOffline_ServesTheRememberedFirstPage()
    {
        var store = new FakeLocalCacheStore();
        var snapshot = Build(store, online: false);

        await snapshot.RememberAsync((Page, 7), page: 1, Xunit.TestContext.Current.CancellationToken);
        var cached = await snapshot.TryReadAsync(page: 1, Xunit.TestContext.Current.CancellationToken);

        cached.Should().NotBeNull();
        cached!.Value.Items.Should().Equal(Page);
        cached.Value.TotalItems.Should().Be(7);
    }

    [Fact]
    public async Task WhenOnline_NeverServesTheSnapshot()
    {
        var store = new FakeLocalCacheStore();
        var offline = Build(store, online: false);
        await offline.RememberAsync((Page, 7), page: 1, Xunit.TestContext.Current.CancellationToken);

        var online = Build(store, online: true);

        online.CanServe(1).Should().BeFalse();
        (await online.TryReadAsync(page: 1, Xunit.TestContext.Current.CancellationToken)).Should().BeNull();
    }

    [Fact]
    public async Task OnlyTheFirstPageIsRemembered()
    {
        var store = new FakeLocalCacheStore();
        var snapshot = Build(store, online: false);

        await snapshot.RememberAsync((Page, 7), page: 2, Xunit.TestContext.Current.CancellationToken);

        store.Keys.Should().BeEmpty();
    }

    [Fact]
    public async Task OnlyTheFirstPageIsServed()
    {
        var store = new FakeLocalCacheStore();
        var snapshot = Build(store, online: false);
        await snapshot.RememberAsync((Page, 7), page: 1, Xunit.TestContext.Current.CancellationToken);

        snapshot.CanServe(2).Should().BeFalse();
        (await snapshot.TryReadAsync(page: 2, Xunit.TestContext.Current.CancellationToken)).Should().BeNull();
    }

    [Fact]
    public async Task WithoutACacheStore_StaysInert()
    {
        // Blazor Server reports the store unavailable: SSR always has the live API, so nothing is
        // written and nothing is ever served.
        var store = new FakeLocalCacheStore { IsAvailable = false };
        var snapshot = Build(store, online: false);

        await snapshot.RememberAsync((Page, 7), page: 1, Xunit.TestContext.Current.CancellationToken);

        store.Keys.Should().BeEmpty();
        snapshot.CanServe(1).Should().BeFalse();
        (await snapshot.TryReadAsync(page: 1, Xunit.TestContext.Current.CancellationToken)).Should().BeNull();
    }

    [Fact]
    public async Task WithNothingCached_ReturnsNull()
    {
        var snapshot = Build(new FakeLocalCacheStore(), online: false);

        (await snapshot.TryReadAsync(page: 1, Xunit.TestContext.Current.CancellationToken)).Should().BeNull();
    }

    [Fact]
    public async Task SnapshotsAreKeyedPerSurface()
    {
        // Two list surfaces sharing one store must not read each other's rows.
        var store = new FakeLocalCacheStore();
        var sessions = new OfflineFirstPageSnapshot<string>(store, new FakeConnectivity(false), "tests.sessions");
        var speakers = new OfflineFirstPageSnapshot<string>(store, new FakeConnectivity(false), "tests.speakers");

        await sessions.RememberAsync((Page, 7), page: 1, Xunit.TestContext.Current.CancellationToken);

        (await speakers.TryReadAsync(page: 1, Xunit.TestContext.Current.CancellationToken)).Should().BeNull();
    }

    // ── Per-user scoping (SEC-Common-86) ──
    [Fact]
    public async Task ASnapshotWrittenForOneUser_IsNotServedToAnother()
    {
        var store = new FakeLocalCacheStore();
        var first = Build(store, online: false, userScope: "7");
        await first.RememberAsync((Page, 7), page: 1, Xunit.TestContext.Current.CancellationToken);

        var second = Build(store, online: false, userScope: "8");
        var cached = await second.TryReadAsync(page: 1, Xunit.TestContext.Current.CancellationToken);

        cached.Should().BeNull(
            "a shared device must not serve the previous account's rows to the next one while offline");
    }

    [Fact]
    public async Task ASnapshotWrittenForAUser_IsServedBackToThatSameUser()
    {
        var store = new FakeLocalCacheStore();
        var snapshot = Build(store, online: false, userScope: "7");

        await snapshot.RememberAsync((Page, 7), page: 1, Xunit.TestContext.Current.CancellationToken);
        var cached = await Build(store, online: false, userScope: "7")
            .TryReadAsync(page: 1, Xunit.TestContext.Current.CancellationToken);

        cached.Should().NotBeNull("scoping must not break the offline path it protects");
    }

    // ── Audience scoping: a privileged reader passes its subject, everyone else the shared key ──
    [Fact]
    public async Task ASubjectScopedSnapshot_IsNotServedToASharedAudienceRead()
    {
        var store = new FakeLocalCacheStore();
        await Build(store, online: false, userScope: "7")
            .RememberAsync((Page, 7), page: 1, Xunit.TestContext.Current.CancellationToken);

        var cached = await Build(store, online: false)
            .TryReadAsync(page: 1, Xunit.TestContext.Current.CancellationToken);

        cached.Should().BeNull("a privileged reader's wider projection must never reach the shared audience");
    }

    [Fact]
    public async Task ASharedAudienceSnapshot_IsServedWhateverTheReaderNowLooksLike()
    {
        // Written while signed in as an ordinary reader, read after the access token expired offline
        // (the reader now looks anonymous): both use the shared key, so the programme is still there.
        var store = new FakeLocalCacheStore();
        await Build(store, online: false)
            .RememberAsync((Page, 7), page: 1, Xunit.TestContext.Current.CancellationToken);

        var cached = await Build(store, online: false, userScope: " ")
            .TryReadAsync(page: 1, Xunit.TestContext.Current.CancellationToken);

        cached.Should().NotBeNull("a blank scope is the shared audience key, so an expired token does not strand the snapshot");
    }

    private static OfflineFirstPageSnapshot<string> Build(ILocalCacheStore store, bool online, string? userScope = null) =>
        new(store, new FakeConnectivity(online), CacheKey, userScope);

    private sealed class FakeConnectivity(bool isOnline) : IConnectivityStatusService
    {
#pragma warning disable CS0067 // The snapshot never subscribes; the event exists only to satisfy the contract.
        public event EventHandler? ConnectivityChanged;
#pragma warning restore CS0067

        public bool IsOnline => isOnline;

        public ValueTask InitializeAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
