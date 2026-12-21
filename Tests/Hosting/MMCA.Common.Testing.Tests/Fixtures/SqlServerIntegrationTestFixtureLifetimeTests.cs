using System.Collections;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using MMCA.Common.Testing.Fixtures;
using Xunit;

namespace MMCA.Common.Testing.Tests.Fixtures;

/// <summary>
/// Drives <see cref="SqlServerIntegrationTestFixtureBase{TEntryPoint}.InitializeAsync"/> up to the point
/// where the host would be built: the probe's <c>CreateFactory</c> throws there, so no host is booted and
/// no database is ever opened. What is asserted is what a test class sees: the process environment the
/// fixture pushes, and when a second fixture is allowed to push its own. These tests write process-wide
/// environment variables, so they run in a collection that never runs beside another class.
/// </summary>
[Collection(FixtureProcessEnvironmentCollection.Name)]
public sealed class SqlServerIntegrationTestFixtureLifetimeTests
{
    private const string TopLevelKey = "ConnectionStrings__SQLServerConnectionString";
    private const string EnvironmentKey = "ASPNETCORE_ENVIRONMENT";

    // Long enough for an ungated second fixture to reach its settings hook on a loaded runner.
    private static readonly TimeSpan OverlapWindow = TimeSpan.FromSeconds(1);

    // Upper bound for steps that should happen promptly; a hang fails instead of wedging the run.
    private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(15);

    // Item 6 pin (green today, and must stay green): with the opt-in left off, the variables pushed
    // before the host is built are exactly today's. The test output folder declares no DataSources, so
    // that is the environment name and the top-level string, nothing more; the per-source fan-out of
    // the default mode is pinned by PushDataSourceOverrides_RepointsEveryDeclaredSqlServerEntryAtTheTestDatabase.
    [Fact]
    public async Task DefaultMode_PushesOnlyTheEnvironmentNameAndTheTopLevelConnectionString()
    {
        var before = SnapshotEnvironment();
        Dictionary<string, string?>? pushed = null;
        var fixture = new ProbeFixture { OnCreateFactory = () => pushed = ChangedSince(before) };

        try
        {
            var act = () => fixture.InitializeAsync().AsTask();
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(ProbeFixture.NoHostMessage);
        }
        finally
        {
            await fixture.DisposeAsync();
            RestoreEnvironment(before);
        }

        pushed.Should().NotBeNull("the probe reached the point where the host would be built");
        pushed!.Keys.Should().BeSubsetOf(
            new[] { EnvironmentKey, TopLevelKey },
            "the default mode pushes no per-source or other variable for a host that declares no DataSources");
        pushed.Should().ContainKey(TopLevelKey).WhoseValue.Should().Be(fixture.ConnectionString);
        fixture.EnvironmentAtHostBuild.Should().Be("Testing");
        new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog
            .Should().StartWith($"{ProbeFixture.Prefix}_", "the throwaway database is named after DatabaseNamePrefix");
    }

    // Item 7: the base passes every setting through process-wide environment variables for the whole
    // life of the fixture, so a second fixture started beside the first must wait until the first has
    // ended. The first fixture's life here ends when its initialisation throws, which is also the case
    // where the gate must be let go so the next fixture is not blocked.
    [Fact]
    public async Task TwoFixturesStartedTogether_TheSecondStartsOnlyOnceTheFirstHasEnded()
    {
        var before = SnapshotEnvironment();
        var cancellation = TestContext.Current.CancellationToken;
        using var releaseFirst = new ManualResetEventSlim();
        var first = new ProbeFixture { OnCreateFactory = () => releaseFirst.Wait(Prompt, cancellation) };
        var second = new ProbeFixture();
        Task? firstRun = null;
        Task? secondRun = null;

        try
        {
            firstRun = Task.Run(() => first.InitializeAsync().AsTask(), cancellation);
            (await CompletesWithin(first.HostBuildReached.Task, Prompt)).Should().BeTrue(
                "the first fixture reaches the host build on its own");

            secondRun = Task.Run(() => second.InitializeAsync().AsTask(), cancellation);
            var secondStartedWhileFirstAlive = await CompletesWithin(second.SettingsPushed.Task, OverlapWindow);

            secondStartedWhileFirstAlive.Should().BeFalse(
                "a second fixture must not push its settings while the first is alive: both write the same process-wide variables");
            Environment.GetEnvironmentVariable(TopLevelKey).Should().Be(
                first.ConnectionString,
                "the first fixture's host still reads its own database while it is alive");

            releaseFirst.Set();
            var firstOutcome = () => firstRun;
            await firstOutcome.Should().ThrowAsync<InvalidOperationException>().WithMessage(ProbeFixture.NoHostMessage);

            (await CompletesWithin(second.SettingsPushed.Task, Prompt)).Should().BeTrue(
                "a fixture whose initialisation threw must not block the next one");
            var secondOutcome = () => secondRun;
            await secondOutcome.Should().ThrowAsync<InvalidOperationException>().WithMessage(ProbeFixture.NoHostMessage);
        }
        finally
        {
            releaseFirst.Set();
            await Settle(firstRun);
            await Settle(secondRun);
            await second.DisposeAsync();
            await first.DisposeAsync();
            RestoreEnvironment(before);
        }
    }

    // Item 7, ruling 1: a fixture whose initialisation throws puts back every variable it changed before
    // the exception leaves, so the next fixture records the true originals.
    [Fact]
    public async Task AFixtureWhoseInitialisationThrew_HasPutTheEnvironmentBackBeforeTheNextStarts()
    {
        var before = SnapshotEnvironment();
        var fixture = new ProbeFixture();

        try
        {
            var act = () => fixture.InitializeAsync().AsTask();
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(ProbeFixture.NoHostMessage);

            Environment.GetEnvironmentVariable(TopLevelKey).Should().Be(
                before.GetValueOrDefault(TopLevelKey),
                "a fixture whose initialisation threw must not leave its connection string for the next fixture to record as the original");
            Environment.GetEnvironmentVariable(EnvironmentKey).Should().Be(
                before.GetValueOrDefault(EnvironmentKey),
                "a fixture whose initialisation threw must not leave the Testing environment name behind");
        }
        finally
        {
            await fixture.DisposeAsync();
            RestoreEnvironment(before);
        }
    }

    // Item 7, ruling 2: a fixture that no longer holds the gate (its initialisation threw) touches
    // neither the environment nor the gate when it is disposed later, as xUnit may do at the end of its
    // class while the next fixture is already alive.
    [Fact]
    public async Task AFixtureWhoseInitialisationThrew_DisposedLater_LeavesTheLiveFixturesEnvironmentAlone()
    {
        var before = SnapshotEnvironment();
        var cancellation = TestContext.Current.CancellationToken;
        using var releaseSecond = new ManualResetEventSlim();
        var first = new ProbeFixture();
        var second = new ProbeFixture { OnCreateFactory = () => releaseSecond.Wait(Prompt, cancellation) };
        Task? secondRun = null;

        try
        {
            var firstOutcome = () => first.InitializeAsync().AsTask();
            await firstOutcome.Should().ThrowAsync<InvalidOperationException>().WithMessage(ProbeFixture.NoHostMessage);

            secondRun = Task.Run(() => second.InitializeAsync().AsTask(), cancellation);
            (await CompletesWithin(second.HostBuildReached.Task, Prompt)).Should().BeTrue(
                "the second fixture starts once the first has ended");

            await first.DisposeAsync();

            Environment.GetEnvironmentVariable(TopLevelKey).Should().Be(
                second.ConnectionString,
                "disposing a fixture whose initialisation threw must not restore variables under the fixture that is alive");
            Environment.GetEnvironmentVariable(EnvironmentKey).Should().Be(
                "Testing",
                "the live fixture's host still needs the Testing environment name");

            releaseSecond.Set();
            var secondOutcome = () => secondRun;
            await secondOutcome.Should().ThrowAsync<InvalidOperationException>().WithMessage(ProbeFixture.NoHostMessage);
        }
        finally
        {
            releaseSecond.Set();
            await Settle(secondRun);
            await second.DisposeAsync();
            await first.DisposeAsync();
            RestoreEnvironment(before);
        }
    }

    // Item 7 pin (green today, and must stay green): disposing twice after a thrown initialisation is
    // safe. Once the gate exists this guards it against a double release.
    [Fact]
    public async Task AFixtureWhoseInitialisationThrew_CanBeDisposedTwice()
    {
        var before = SnapshotEnvironment();
        var fixture = new ProbeFixture();

        try
        {
            var initialise = () => fixture.InitializeAsync().AsTask();
            await initialise.Should().ThrowAsync<InvalidOperationException>().WithMessage(ProbeFixture.NoHostMessage);

            var disposeTwice = async () =>
            {
                await fixture.DisposeAsync();
                await fixture.DisposeAsync();
            };

            await disposeTwice.Should().NotThrowAsync("disposing twice must not release the gate twice");
        }
        finally
        {
            RestoreEnvironment(before);
        }
    }

    private static async Task<bool> CompletesWithin(Task task, TimeSpan window)
    {
        var finished = await Task.WhenAny(task, Task.Delay(window, TestContext.Current.CancellationToken));
        return finished == task;
    }

    // Waits for a probe run to end without rethrowing: the probe always throws at the host build, and
    // the assertions above own the outcome (a run that never ends is reported there).
    private static async Task Settle(Task? run)
    {
        if (run is not null)
        {
            await CompletesWithin(run, Prompt);
        }
    }

    private static Dictionary<string, string?> SnapshotEnvironment()
    {
        var snapshot = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            snapshot[(string)entry.Key] = (string?)entry.Value;
        }

        return snapshot;
    }

    private static Dictionary<string, string?> ChangedSince(Dictionary<string, string?> before)
    {
        var now = SnapshotEnvironment();
        var changed = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in now)
        {
            if (!before.TryGetValue(key, out var original) || !string.Equals(original, value, StringComparison.Ordinal))
            {
                changed[key] = value;
            }
        }

        foreach (var key in before.Keys.Where(key => !now.ContainsKey(key)))
        {
            changed[key] = null;
        }

        return changed;
    }

    // The fixtures under test restore what they pushed, but a failing run may leave two fixtures'
    // values interleaved; put the process back exactly as it was so no later test inherits them.
    private static void RestoreEnvironment(Dictionary<string, string?> before)
    {
        foreach (var (key, _) in ChangedSince(before))
        {
            Environment.SetEnvironmentVariable(key, before.GetValueOrDefault(key));
        }
    }

    /// <summary>
    /// A fixture that records when the base hands it the settings hook and throws where the host would
    /// be built, so the whole lifetime up to that point runs with no host and no database.
    /// </summary>
    private sealed class ProbeFixture : SqlServerIntegrationTestFixtureBase<ProbeEntryPoint>
    {
        public const string NoHostMessage = "probe: no host is built in this test";
        public const string Prefix = "ProbeFixture";

        public TaskCompletionSource SettingsPushed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource HostBuildReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Action? OnCreateFactory { get; init; }

        public string? EnvironmentAtHostBuild { get; private set; }

        // Never set, so the base falls back to its LocalDB default; nothing here opens a connection.
        protected override string SqlBaseEnvironmentVariable => "MMCA_TEST_PROBE_FIXTURE_SQL_BASE_UNSET";

        protected override string DatabaseNamePrefix => Prefix;

        protected override void ConfigureTestEnvironment(Action<string, string?> setEnvironmentVariable) =>
            SettingsPushed.TrySetResult();

        protected override WebApplicationFactory<ProbeEntryPoint> CreateFactory()
        {
            EnvironmentAtHostBuild = Environment.GetEnvironmentVariable(EnvironmentKey);
            HostBuildReached.TrySetResult();
            OnCreateFactory?.Invoke();
            throw new InvalidOperationException(NoHostMessage);
        }
    }

    private sealed class ProbeEntryPoint;
}

/// <summary>
/// The test classes that start integration fixtures write process-wide environment variables, so they
/// never run beside another class.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class FixtureProcessEnvironmentCollection
{
    /// <summary>The collection name.</summary>
    public const string Name = "FixtureProcessEnvironment";
}
