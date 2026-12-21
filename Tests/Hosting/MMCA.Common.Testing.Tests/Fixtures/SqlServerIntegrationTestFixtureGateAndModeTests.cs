using System.Collections;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using MMCA.Common.Testing.Fixtures;
using Xunit;

namespace MMCA.Common.Testing.Tests.Fixtures;

/// <summary>
/// Pins, written after the code, for the two fixture changes of the wave: the opt-in database per data
/// source (what a test class reads from <c>DataSourceConnectionStrings</c> and what the host would read
/// from the process environment) and the process-wide gate's timeout path. Like the lifetime tests, the
/// probes throw where the host would be built, so no host boots and no database is opened. These tests
/// write process-wide environment variables and a settings file into the test output folder, so they run
/// in the collection that never runs beside another class.
/// </summary>
[Collection(FixtureProcessEnvironmentCollection.Name)]
public sealed class SqlServerIntegrationTestFixtureGateAndModeTests
{
    private const string TopLevelKey = "ConnectionStrings__SQLServerConnectionString";
    private const string EnvironmentKey = "ASPNETCORE_ENVIRONMENT";
    private const string TestingSettingsFileName = "appsettings.Testing.json";

    private static readonly string[] DeclaredSources = ["Conference", "Engagement"];

    // Short enough to keep the suite fast, long enough that a free gate is always taken within it.
    private static readonly TimeSpan ShortGateTimeout = TimeSpan.FromMilliseconds(300);

    // Upper bound for steps that should happen promptly; a hang fails instead of wedging the run.
    private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(15);

    // Item 6: with the opt-in on, the fixture still names its own database in the top-level string, and
    // by the time the host would be built every declared SQL Server source has a database of its own,
    // named {database}_{source}, which is both what the test reads by name and what the host reads.
    [Fact]
    public async Task DatabasePerDataSource_FillsDataSourceConnectionStringsBeforeTheHostIsBuilt()
    {
        var before = SnapshotEnvironment();
        using var settings = DeclaredSourcesSettings.Write();
        Dictionary<string, string?>? pushed = null;
        IReadOnlyDictionary<string, string>? exposedAtHostBuild = null;
        ModeProbe? fixture = null;
        fixture = new ModeProbe
        {
            PerSource = true,
            OnCreateFactory = () =>
            {
                pushed = ChangedSince(before);
                exposedAtHostBuild = fixture!.DataSourceConnectionStrings;
            },
        };

        try
        {
            var act = () => fixture.InitializeAsync().AsTask();
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(ModeProbe.NoHostMessage);
        }
        finally
        {
            await fixture.DisposeAsync();
            RestoreEnvironment(before);
        }

        pushed.Should().NotBeNull("the probe reached the point where the host would be built");
        pushed!.Should().ContainKey(TopLevelKey).WhoseValue.Should().Be(
            fixture.ConnectionString,
            "the top-level string still names the fixture's own database in the per-source mode");

        exposedAtHostBuild.Should().NotBeNull();
        exposedAtHostBuild!.Keys.Should().BeEquivalentTo(
            DeclaredSources,
            "every SQL Server source the host declares is exposed by name before the host is built");

        var ownCatalog = new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog;
        foreach (var source in DeclaredSources)
        {
            var variable = $"DataSources__{source}__SQLServerConnectionString";
            pushed.Should().ContainKey(variable).WhoseValue.Should().Be(
                exposedAtHostBuild[source],
                "the string a test reads for {0} is the one its host is given",
                source);
            new SqlConnectionStringBuilder(exposedAtHostBuild[source]).InitialCatalog.Should().Be(
                $"{ownCatalog}_{source}",
                "the per-source database is the fixture database name, an underscore and the source name");
        }

        exposedAtHostBuild.Values.Should().NotContain(fixture.ConnectionString);
    }

    // Item 6, default mode: the same host declaration, the opt-in left off. Nothing is exposed by source
    // and every declared source is re-pointed at the fixture's one database, as before the opt-in existed.
    [Fact]
    public async Task DefaultMode_LeavesDataSourceConnectionStringsEmpty()
    {
        var before = SnapshotEnvironment();
        using var settings = DeclaredSourcesSettings.Write();
        Dictionary<string, string?>? pushed = null;
        int? exposedCountAtHostBuild = null;
        ModeProbe? fixture = null;
        fixture = new ModeProbe
        {
            OnCreateFactory = () =>
            {
                pushed = ChangedSince(before);
                exposedCountAtHostBuild = fixture!.DataSourceConnectionStrings.Count;
            },
        };

        try
        {
            var act = () => fixture.InitializeAsync().AsTask();
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(ModeProbe.NoHostMessage);
        }
        finally
        {
            await fixture.DisposeAsync();
            RestoreEnvironment(before);
        }

        exposedCountAtHostBuild.Should().Be(0, "the default mode exposes no per-source database");
        fixture.DataSourceConnectionStrings.Should().BeEmpty();
        pushed.Should().NotBeNull("the probe reached the point where the host would be built");
        foreach (var source in DeclaredSources)
        {
            pushed!.Should().ContainKey($"DataSources__{source}__SQLServerConnectionString").WhoseValue.Should().Be(
                fixture.ConnectionString,
                "in the default mode every declared source shares the fixture's one database");
        }
    }

    // Item 7: a second fixture that cannot get the gate within its timeout fails, and the failure names
    // the fixture that holds it. The timed-out fixture neither took the gate nor let it go: while the
    // holder lives the gate still turns others away, and once the holder ends the next fixture starts.
    [Fact]
    public async Task GateTimeout_NamesTheHolder_AndLeavesTheGateToTheNextFixture()
    {
        var before = SnapshotEnvironment();
        var cancellation = TestContext.Current.CancellationToken;
        using var releaseHolder = new ManualResetEventSlim();
        var holder = new GateHolderProbe { OnCreateFactory = () => releaseHolder.Wait(Prompt, cancellation) };
        var timedOut = new LateProbe { GateTimeout = ShortGateTimeout };
        var turnedAway = new LateProbe { GateTimeout = ShortGateTimeout };
        var next = new LateProbe { GateTimeout = Prompt };
        Task? holderRun = null;

        try
        {
            holderRun = Task.Run(() => holder.InitializeAsync().AsTask(), cancellation);
            (await CompletesWithin(holder.HostBuildReached.Task, Prompt)).Should().BeTrue(
                "the holder reaches the host build on its own");

            var lateStart = () => timedOut.InitializeAsync().AsTask();
            (await lateStart.Should().ThrowAsync<TimeoutException>()).Which.Message.Should().Contain(
                typeof(GateHolderProbe).FullName!,
                "the timeout names the fixture that holds the process environment");
            timedOut.SettingsPushed.Task.IsCompleted.Should().BeFalse("a fixture that timed out pushes nothing");
            Environment.GetEnvironmentVariable(TopLevelKey).Should().Be(
                holder.ConnectionString,
                "the holder's host still reads its own database");

            var stillHeld = () => turnedAway.InitializeAsync().AsTask();
            await stillHeld.Should().ThrowAsync<TimeoutException>(
                "the timed-out fixture did not let the gate go while the holder is alive");

            releaseHolder.Set();
            var holderOutcome = () => holderRun;
            await holderOutcome.Should().ThrowAsync<InvalidOperationException>().WithMessage(
                ModeProbe.NoHostMessage,
                "the holder lets the gate go exactly once (a second release would surface instead)");

            var nextStart = () => next.InitializeAsync().AsTask();
            await nextStart.Should().ThrowAsync<InvalidOperationException>().WithMessage(
                ModeProbe.NoHostMessage,
                "the next fixture takes the gate once the holder has ended");
            next.HostBuildReached.Task.IsCompleted.Should().BeTrue();
        }
        finally
        {
            releaseHolder.Set();
            await Settle(holderRun);
            await next.DisposeAsync();
            await turnedAway.DisposeAsync();
            await timedOut.DisposeAsync();
            await holder.DisposeAsync();
            RestoreEnvironment(before);
        }
    }

    // Item 7: xUnit disposes a fixture whose initialisation failed. Disposing the timed-out one while the
    // holder is alive throws nothing, restores nothing under the holder, and does not release its gate.
    [Fact]
    public async Task ATimedOutFixture_DisposedWhileTheHolderLives_LeavesTheHolderAlone()
    {
        var before = SnapshotEnvironment();
        var cancellation = TestContext.Current.CancellationToken;
        using var releaseHolder = new ManualResetEventSlim();
        var holder = new GateHolderProbe { OnCreateFactory = () => releaseHolder.Wait(Prompt, cancellation) };
        var timedOut = new LateProbe { GateTimeout = ShortGateTimeout };
        var turnedAway = new LateProbe { GateTimeout = ShortGateTimeout };
        Task? holderRun = null;

        try
        {
            holderRun = Task.Run(() => holder.InitializeAsync().AsTask(), cancellation);
            (await CompletesWithin(holder.HostBuildReached.Task, Prompt)).Should().BeTrue(
                "the holder reaches the host build on its own");

            var lateStart = () => timedOut.InitializeAsync().AsTask();
            await lateStart.Should().ThrowAsync<TimeoutException>();

            var dispose = async () => await timedOut.DisposeAsync();
            await dispose.Should().NotThrowAsync("disposing a fixture that never got the gate is safe");

            Environment.GetEnvironmentVariable(TopLevelKey).Should().Be(
                holder.ConnectionString,
                "disposing the timed-out fixture must not restore variables under the live holder");
            Environment.GetEnvironmentVariable(EnvironmentKey).Should().Be(
                "Testing",
                "the live holder's host still needs the Testing environment name");

            var stillHeld = () => turnedAway.InitializeAsync().AsTask();
            await stillHeld.Should().ThrowAsync<TimeoutException>(
                "disposing the timed-out fixture did not release the holder's gate");

            releaseHolder.Set();
            var holderOutcome = () => holderRun;
            await holderOutcome.Should().ThrowAsync<InvalidOperationException>().WithMessage(
                ModeProbe.NoHostMessage,
                "the holder's own release still finds the gate taken (no extra release happened)");
        }
        finally
        {
            releaseHolder.Set();
            await Settle(holderRun);
            await turnedAway.DisposeAsync();
            await timedOut.DisposeAsync();
            await holder.DisposeAsync();
            RestoreEnvironment(before);
        }
    }

    private static async Task<bool> CompletesWithin(Task task, TimeSpan window)
    {
        var finished = await Task.WhenAny(task, Task.Delay(window, TestContext.Current.CancellationToken));
        return finished == task;
    }

    // Waits for a probe run to end without rethrowing; the assertions above own the outcome.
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

    // Puts the process back exactly as it was, whatever a failing run left behind.
    private static void RestoreEnvironment(Dictionary<string, string?> before)
    {
        foreach (var (key, _) in ChangedSince(before))
        {
            Environment.SetEnvironmentVariable(key, before.GetValueOrDefault(key));
        }
    }

    /// <summary>
    /// The probe's host declaration: an <c>appsettings.Testing.json</c> naming two SQL Server sources,
    /// written into the content root the fixture resolves for the probe's entry point (the test output
    /// folder, since the Mvc.Testing manifest does not list the test assembly) and deleted on dispose.
    /// </summary>
    private sealed class DeclaredSourcesSettings : IDisposable
    {
        private readonly string _path;

        private DeclaredSourcesSettings(string path) => _path = path;

        public static DeclaredSourcesSettings Write()
        {
            var contentRoot = HostDataSourceDiscovery.ResolveContentRoot(
                typeof(ProbeEntryPoint).Assembly.FullName!,
                AppContext.BaseDirectory);
            contentRoot.Should().Be(
                AppContext.BaseDirectory,
                "the probe's settings go to the test output folder and nowhere else");

            var path = Path.Combine(contentRoot, TestingSettingsFileName);

            // CreateNew: never overwrite a settings file this test did not write.
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write("""
                    { "DataSources": {
                    """ + """
                    "Conference": { "SQLServerConnectionString": "Server=localhost;Database=Probe_Conference" },
                    """ + """
                    "Engagement": { "SQLServerConnectionString": "Server=localhost;Database=Probe_Engagement" } } }
                    """);
            }

            return new DeclaredSourcesSettings(path);
        }

        public void Dispose() => File.Delete(_path);
    }

    /// <summary>
    /// A fixture that throws where the host would be built, with the opt-in mode and the gate timeout
    /// set per instance. Subclassed only so the holder and the late arrivals are different types.
    /// </summary>
    private class ModeProbe : SqlServerIntegrationTestFixtureBase<ProbeEntryPoint>
    {
        public const string NoHostMessage = "probe: no host is built in this test";

        public bool PerSource { get; init; }

        public TimeSpan GateTimeout { get; init; } = Prompt;

        public Action? OnCreateFactory { get; init; }

        public TaskCompletionSource SettingsPushed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource HostBuildReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Never set, so the base falls back to its LocalDB default; nothing here opens a connection.
        protected override string SqlBaseEnvironmentVariable => "MMCA_TEST_PROBE_FIXTURE_SQL_BASE_UNSET";

        protected override string DatabaseNamePrefix => "ModeProbe";

        protected override bool UseDatabasePerDataSource => PerSource;

        protected override TimeSpan EnvironmentGateTimeout => GateTimeout;

        protected override void ConfigureTestEnvironment(Action<string, string?> setEnvironmentVariable) =>
            SettingsPushed.TrySetResult();

        protected override WebApplicationFactory<ProbeEntryPoint> CreateFactory()
        {
            HostBuildReached.TrySetResult();
            OnCreateFactory?.Invoke();
            throw new InvalidOperationException(NoHostMessage);
        }
    }

    private sealed class GateHolderProbe : ModeProbe;

    private sealed class LateProbe : ModeProbe;

    private sealed class ProbeEntryPoint;
}
