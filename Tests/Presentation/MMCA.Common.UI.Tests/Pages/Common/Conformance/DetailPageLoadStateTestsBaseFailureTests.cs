using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using AwesomeAssertions;
using Bunit.Extensions.WaitForHelpers;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Testing.UI.Pages;
using MMCA.Common.UI.Components.PageState;

namespace MMCA.Common.UI.Tests.Pages.Common.Conformance;

/// <summary>
/// Proves <see cref="DetailPageLoadStateTestsBase{TPage, TId, TDto}"/> can fail: each inherited fact
/// that pins a wiring mistake throws when run against a page that makes that mistake, while a fact
/// the mistake does not touch still passes in the same harness (so the throw is the assertion, not a
/// broken set-up). The probe subclasses are private, so xUnit never collects their inherited facts;
/// the tests call those facts directly.
/// </summary>
public sealed class DetailPageLoadStateTestsBaseFailureTests
{
    [Fact]
    public async Task APageThatRendersNotFoundForEveryFailure_FailsTheRetryFact()
    {
        await using var probe = new Probe<NotFoundForEveryFailurePage>();

        Action control = probe.WhenTheRecordIsNotFound_RendersTheNotFoundState;
        control.Should().NotThrow("a real 404 still renders the not-found text on this page");

        await using var sut = new Probe<NotFoundForEveryFailurePage>();
        Action act = sut.WhenTheFetchFails_RendersTheErrorWithRetry_AndRetryFetchesAgain;

        act.Should().Throw<WaitForFailedException>(
            "a transport failure that reads \"not found\" tells the reader not to try again, so the load-failed alert never appears");
    }

    [Fact]
    public async Task APageThatIgnoresTheLoadGuard_FailsTheSupersededLoadFact()
    {
        await using var probe = new Probe<IgnoresLoadGuardPage>();

        Action control = probe.WhenTheFetchFails_RendersTheErrorWithRetry_AndRetryFetchesAgain;
        control.Should().NotThrow("the guard only matters when two loads overlap");

        await using var sut = new Probe<IgnoresLoadGuardPage>();
        Func<Task> act = sut.WhenTheRouteIdChangesBeforeTheFirstFetchCompletes_TheStaleResultIsDropped;

        // The stale record lands where the newer route's record should be, so the fact's final
        // markup assertions name the record the reader left.
        var stale = ProbeDetailPageFetch.Record(ProbeDetailPageFetch.LoadedId).Name;
        await act.Should().ThrowAsync<Exception>().WithMessage("*" + stale + "*");
    }

    // Over a real HttpClient the late answer crosses the thread pool before it reaches the page, so a fact
    // that looks too early passes for the faulty page now and then. One pass in these runs is a failure.
    [Fact]
    public async Task APageThatIgnoresTheLoadGuard_OverARealHttpClient_FailsTheSupersededLoadFactEveryTime()
    {
        const int runs = 40;
        var stale = ProbeDetailPageFetch.Record(ProbeDetailPageFetch.LoadedId).Name;
        var caught = 0;

        for (var run = 0; run < runs; run++)
        {
            await using var sut = new HttpProbe<IgnoresLoadGuardPage>(passesTheToken: false);
            var outcome = await Record.ExceptionAsync(sut.WhenTheRouteIdChangesBeforeTheFirstFetchCompletes_TheStaleResultIsDropped);
            if (outcome?.Message.Contains(stale, StringComparison.Ordinal) == true)
            {
                caught++;
            }
        }

        caught.Should().Be(runs, "the page shows the superseded record on every run");
    }

    // A correct page passes whether its late answer arrives and is dropped or its request was cancelled.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACorrectPage_OverARealHttpClient_PassesTheSupersededLoadFact(bool passesTheToken)
    {
        await using var sut = new HttpProbe<ProbeDetailPage>(passesTheToken);

        Func<Task> act = sut.WhenTheRouteIdChangesBeforeTheFirstFetchCompletes_TheStaleResultIsDropped;

        await act.Should().NotThrowAsync();
        sut.Answered.Should().Contain(ProbeDetailPageFetch.OtherId);
        sut.Answered.Contains(ProbeDetailPageFetch.LoadedId).Should().Be(
            !passesTheToken,
            "without the token the late answer reaches the page, which has to drop it itself");
    }

    /// <summary>Collapses a failed load into the not-found body, so Retry never renders.</summary>
    public sealed class NotFoundForEveryFailurePage : ProbeDetailPage
    {
        protected override DetailLoadState RenderedState(DetailLoadState state) =>
            state == DetailLoadState.Failed ? DetailLoadState.NotFound : state;
    }

    /// <summary>Adopts every successful response, including one for a route id the reader already left.</summary>
    public sealed class IgnoresLoadGuardPage : ProbeDetailPage
    {
        protected override bool HonorsLoadGuard => false;
    }

    private class Probe<TPage> : DetailPageLoadStateTestsBase<TPage, int, ProbeRecord>
        where TPage : ProbeDetailPage
    {
        private readonly ProbeDetailPageFetch _fetch;

        public Probe() => _fetch = new ProbeDetailPageFetch(Services);

        protected override int LoadedId => ProbeDetailPageFetch.LoadedId;

        protected override int OtherId => ProbeDetailPageFetch.OtherId;

        protected override string NotFoundText => ProbeDetailPage.NotFoundText;

        protected override ProbeRecord CreateRecord(int id) => ProbeDetailPageFetch.Record(id);

        protected override string RecordMarker(int id) => ProbeDetailPageFetch.Record(id).Name;

        protected override void SetupFetch(int id, Func<Task<Result<ProbeRecord>>> fetch) => _fetch.Setup(id, fetch);
    }

    /// <summary>The same probe with the page behind a real <see cref="HttpClient"/> instead of a double.</summary>
    private sealed class HttpProbe<TPage> : Probe<TPage>
        where TPage : ProbeDetailPage
    {
        // Registered by a factory, so the container that made the client disposes it with the page.
        public HttpProbe(bool passesTheToken) =>
            Services.AddSingleton<IProbeRecordClient>(_ => new HttpRecordClient(passesTheToken, Fetches, Answered));

        /// <summary>Gets the ids whose record the client handed to the page.</summary>
        public ConcurrentQueue<int> Answered { get; } = new();

        private Dictionary<int, Func<Task<Result<ProbeRecord>>>> Fetches { get; } = [];

        protected override void SetupFetch(int id, Func<Task<Result<ProbeRecord>>> fetch) => Fetches[id] = fetch;
    }

    private sealed class HttpRecordClient(
        bool passesTheToken,
        IReadOnlyDictionary<int, Func<Task<Result<ProbeRecord>>>> fetches,
        ConcurrentQueue<int> answered) : IProbeRecordClient, IDisposable
    {
        private readonly HttpClient _http = new(new RecordHandler(fetches)) { BaseAddress = new Uri("https://api.test/") };

        public async Task<Result<ProbeRecord>> GetAsync(int id, CancellationToken cancellationToken)
        {
            var record = await _http.GetFromJsonAsync<ProbeRecord>(
                new Uri("records/" + id.ToString(CultureInfo.InvariantCulture), UriKind.Relative),
                passesTheToken ? cancellationToken : CancellationToken.None);
            answered.Enqueue(id);
            return Result.Success(record!);
        }

        public void Dispose() => _http.Dispose();
    }

    /// <summary>Answers <c>GET records/{id}</c> with the record the fact set up, once the fact releases it.</summary>
    private sealed class RecordHandler(IReadOnlyDictionary<int, Func<Task<Result<ProbeRecord>>>> fetches) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var id = int.Parse(request.RequestUri!.Segments[^1], CultureInfo.InvariantCulture);
            var record = await fetches[id]().WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(record.Value) };
        }
    }
}
