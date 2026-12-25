using AwesomeAssertions;
using MMCA.Common.UI.Maui.Capabilities.Geo;
using MMCA.Common.UI.Services.Capabilities.Geo;

namespace MMCA.Common.UI.Tests.Services.Capabilities.Geo;

/// <summary>
/// The native location read behind the "About N miles from your location" line. An approximate grant is
/// an answer, not a refusal: it must yield a position and the app must not ask again. The types ship in
/// the MAUI-TFM package but use no MAUI API, so the test project compiles them as linked source.
/// <para>
/// <see cref="FakeLocationPlatform"/> follows MAUI Essentials on Android (10.0.130 and 11.0.20): both
/// <c>Geolocation</c> reads call <c>Permissions.RequestAsync&lt;LocationWhenInUse&gt;</c> first, which
/// returns at once only when coarse AND fine are granted; otherwise it shows the system prompt on the
/// main thread and throws off it.
/// </para>
/// </summary>
public sealed class LocationReaderTests
{
    private static readonly GeoPoint LastKnownPoint = new(33.75, -84.39);
    private static readonly GeoPoint CurrentPoint = new(33.95, -84.55);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Approximate grant
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApproximateGrant_WithAFreshLastKnownPosition_ReturnsIt_WithoutAskingAgain(bool onMainThread)
    {
        var platform = new FakeLocationPlatform(LocationGrant.Approximate) { OnMainThread = onMainThread, LastKnown = Fresh(LastKnownPoint) };

        var point = await new LocationReader(platform).ReadAsync(Ct);

        platform.Prompts.Should().Be(0, "the user already chose approximate location");
        point.Should().Be(LastKnownPoint);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApproximateGrant_WithNoLastKnownPosition_ReadsTheCurrentOne_WithoutAskingAgain(bool onMainThread)
    {
        var platform = new FakeLocationPlatform(LocationGrant.Approximate) { OnMainThread = onMainThread, Current = Fresh(CurrentPoint) };

        var point = await new LocationReader(platform).ReadAsync(Ct);

        platform.Prompts.Should().Be(0, "the user already chose approximate location");
        point.Should().Be(CurrentPoint);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApproximateGrant_WithAStaleLastKnownPosition_ReadsTheCurrentOne_WithoutAskingAgain(bool onMainThread)
    {
        var platform = new FakeLocationPlatform(LocationGrant.Approximate)
        {
            OnMainThread = onMainThread,
            LastKnown = Stale(LastKnownPoint),
            Current = Fresh(CurrentPoint),
        };

        var point = await new LocationReader(platform).ReadAsync(Ct);

        platform.Prompts.Should().Be(0, "the user already chose approximate location");
        point.Should().Be(CurrentPoint);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstVisit_AnsweredApproximate_ReturnsAPosition_AfterOnePrompt(bool onMainThread)
    {
        var platform = new FakeLocationPlatform(LocationGrant.None)
        {
            OnMainThread = onMainThread,
            Answer = LocationGrant.Approximate,
            LastKnown = Fresh(LastKnownPoint),
        };

        var point = await new LocationReader(platform).ReadAsync(Ct);

        platform.Prompts.Should().Be(1, "the only question is the reader's own first one");
        point.Should().Be(LastKnownPoint);
    }

    [Fact]
    public async Task ApproximateGrant_WithLocationServicesOff_ReturnsNull_WithoutAskingAgain()
    {
        var platform = new FakeLocationPlatform(LocationGrant.Approximate) { ServicesOn = false };

        var point = await new LocationReader(platform).ReadAsync(Ct);

        platform.Prompts.Should().Be(0, "asking for the permission cannot turn location services on");
        point.Should().BeNull();
    }

    // Precise grant, refusal, failures: unchanged
    [Fact]
    public async Task PreciseGrant_WithAFreshLastKnownPosition_ReturnsIt()
    {
        var platform = new FakeLocationPlatform(LocationGrant.Full) { LastKnown = Fresh(LastKnownPoint), Current = Fresh(CurrentPoint) };

        var point = await new LocationReader(platform).ReadAsync(Ct);

        point.Should().Be(LastKnownPoint);
        platform.Prompts.Should().Be(0);
    }

    [Fact]
    public async Task PreciseGrant_WithAStaleLastKnownPosition_ReadsTheCurrentOne()
    {
        var platform = new FakeLocationPlatform(LocationGrant.Full) { LastKnown = Stale(LastKnownPoint), Current = Fresh(CurrentPoint) };

        var point = await new LocationReader(platform).ReadAsync(Ct);

        point.Should().Be(CurrentPoint);
        platform.Prompts.Should().Be(0);
    }

    [Fact]
    public async Task FirstVisit_AnsweredPrecise_ReturnsAPosition_AfterOnePrompt()
    {
        var platform = new FakeLocationPlatform(LocationGrant.None) { Answer = LocationGrant.Full, LastKnown = Fresh(LastKnownPoint) };

        var point = await new LocationReader(platform).ReadAsync(Ct);

        point.Should().Be(LastKnownPoint);
        platform.Prompts.Should().Be(1);
    }

    [Fact]
    public async Task Refusal_ReturnsNull_WithoutReadingAPosition()
    {
        var platform = new FakeLocationPlatform(LocationGrant.None) { Answer = LocationGrant.None, LastKnown = Fresh(LastKnownPoint) };

        var point = await new LocationReader(platform).ReadAsync(Ct);

        point.Should().BeNull();
        platform.Prompts.Should().Be(1);
        platform.Reads.Should().Be(0);
    }

    // The reader is one instance for the app, and a page reads the position each time it opens.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AfterARefusal_LaterReadsDoNotAskAgain(bool onMainThread)
    {
        var platform = new FakeLocationPlatform(LocationGrant.None)
        {
            OnMainThread = onMainThread,
            Answer = LocationGrant.None,
            LastKnown = Fresh(LastKnownPoint),
        };
        var reader = new LocationReader(platform);

        var first = await reader.ReadAsync(Ct);
        var second = await reader.ReadAsync(Ct);
        var third = await reader.ReadAsync(Ct);

        new[] { first, second, third }.Should().AllBeEquivalentTo((GeoPoint?)null);
        platform.Prompts.Should().Be(1, "the user answered the question once");
        platform.Reads.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AfterARefusal_AGrantGivenInTheDeviceSettings_IsUsed_WithoutAskingAgain(bool precise)
    {
        var platform = new FakeLocationPlatform(LocationGrant.None) { Answer = LocationGrant.None, LastKnown = Fresh(LastKnownPoint) };
        var reader = new LocationReader(platform);
        await reader.ReadAsync(Ct);
        await reader.ReadAsync(Ct);

        platform.ChangeInSettings(precise ? LocationGrant.Full : LocationGrant.Approximate);
        var point = await reader.ReadAsync(Ct);

        point.Should().Be(LastKnownPoint, "the refusal stops the question, not the reading");
        platform.Prompts.Should().Be(1, "the user answered the question once");
    }

    [Fact]
    public async Task PreciseGrant_WithLocationServicesOff_ReturnsNull()
    {
        var platform = new FakeLocationPlatform(LocationGrant.Full) { ServicesOn = false };

        var point = await new LocationReader(platform).ReadAsync(Ct);

        point.Should().BeNull();
        platform.Prompts.Should().Be(0);
    }

    [Fact]
    public async Task ACancelledRead_PropagatesTheCancellation()
    {
        var platform = new FakeLocationPlatform(LocationGrant.Full) { Current = Fresh(CurrentPoint) };
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var read = () => new LocationReader(platform).ReadAsync(cts.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    private static LocationFix Fresh(GeoPoint point) => new(point, DateTimeOffset.UtcNow);

    private static LocationFix Stale(GeoPoint point) => new(point, DateTimeOffset.UtcNow.AddHours(-1));

    private sealed class FakeLocationPlatform(LocationGrant grant) : ILocationPlatform
    {
        private LocationGrant _grant = grant;

        /// <summary>What the user answers when a prompt is shown.</summary>
        public LocationGrant Answer { get; init; } = grant;

        /// <summary>Whether the library reads run on the main thread, the only place it can show its prompt.</summary>
        public bool OnMainThread { get; init; } = true;

        public bool ServicesOn { get; init; } = true;

        public LocationFix? LastKnown { get; init; }

        public LocationFix? Current { get; init; }

        /// <summary>Times the user was asked for the location permission.</summary>
        public int Prompts { get; private set; }

        /// <summary>Times a position was asked for, by any route.</summary>
        public int Reads { get; private set; }

        /// <summary>The user changes the permission in the device settings, without a prompt.</summary>
        public void ChangeInSettings(LocationGrant grant) => _grant = grant;

        public Task<LocationGrant> CheckGrantAsync() => Task.FromResult(_grant);

        public Task<LocationGrant> RequestGrantAsync()
        {
            Prompts++;
            _grant = Answer;
            return Task.FromResult(_grant);
        }

        public Task<LocationFix?> GetLastKnownAsync()
        {
            Reads++;
            RequestInsideTheLibrary();
            return Task.FromResult(ServicesOn ? LastKnown : null);
        }

        public Task<LocationFix?> GetCurrentAsync(CancellationToken cancellationToken)
        {
            Reads++;
            RequestInsideTheLibrary();
            return ReadCurrent(cancellationToken);
        }

        public Task<LocationFix?> GetLastKnownApproximateAsync()
        {
            Reads++;
            return Task.FromResult(ServicesOn ? LastKnown : null);
        }

        public Task<LocationFix?> GetCurrentApproximateAsync(CancellationToken cancellationToken)
        {
            Reads++;
            return ReadCurrent(cancellationToken);
        }

        private Task<LocationFix?> ReadCurrent(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ServicesOn
                ? Task.FromResult(Current)
                : throw new InvalidOperationException("Location services are not enabled on device.");
        }

        private void RequestInsideTheLibrary()
        {
            if (_grant is LocationGrant.Full)
            {
                return;
            }

            if (!OnMainThread)
            {
                throw new InvalidOperationException("Permission request must be invoked on main thread.");
            }

            Prompts++;
            _grant = Answer;
        }
    }
}
