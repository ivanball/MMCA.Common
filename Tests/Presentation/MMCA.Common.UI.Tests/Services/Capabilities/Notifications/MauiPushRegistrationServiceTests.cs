using System.Globalization;
using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.UI.Maui.Capabilities.Notifications;
using MMCA.Common.UI.Services.Capabilities.DeviceStorage;
using MMCA.Common.UI.Services.Capabilities.Notifications;
using Moq;

namespace MMCA.Common.UI.Tests.Services.Capabilities.Notifications;

/// <summary>
/// Tests for <see cref="MauiPushRegistrationService"/> (ADR-044). The class ships in the MAUI-TFM
/// package, which no net10.0 test project can reference, but it uses no MAUI API, so the test
/// project compiles the one source file directly (see the linked <c>Compile</c> item in the csproj).
/// </summary>
public sealed class MauiPushRegistrationServiceTests : IDisposable
{
    private const string InstallationIdKey = "mmca.push.installationId";
    private const string TakenId = "0123456789abcdef0123456789abcdef";

    private static readonly PushDeviceToken Token = new("fcmv1", "fcm-registration-token");

    private readonly InMemoryDevicePreferences _preferences = new();
    private readonly RecordingHandler _handler = new();
    private readonly CapturingLogger _logger = new();
    private readonly Mock<IPushDeviceTokenProvider> _tokenProvider = new();
    private readonly MauiPushRegistrationService _sut;

    public MauiPushRegistrationServiceTests()
    {
        _tokenProvider
            .Setup(x => x.GetTokenAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Token);
        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory
            .Setup(x => x.CreateClient("APIClient"))
            .Returns(() => new HttpClient(_handler, disposeHandler: false) { BaseAddress = new Uri("https://api.test/") });

        _sut = new MauiPushRegistrationService(
            _tokenProvider.Object,
            httpClientFactory.Object,
            _preferences,
            _logger);
    }

    // L176 review (R1): the server answers 409 when the persisted installation id belongs to another
    // user's device. The id is never rotated otherwise, so without a fresh id this device could never
    // register again.
    [Fact]
    public async Task RegisterAsync_WhenTheServerReportsAConflict_MintsAPersistedNewIdAndRetriesOnce()
    {
        await _preferences.SetAsync(InstallationIdKey, TakenId, TestContext.Current.CancellationToken);
        _handler.Responses.Enqueue(HttpStatusCode.Conflict);
        _handler.Responses.Enqueue(HttpStatusCode.NoContent);

        var registered = await _sut.RegisterAsync(TestContext.Current.CancellationToken);

        registered.Should().BeTrue();
        _handler.InstallationIds.Should().HaveCount(2);
        _handler.InstallationIds[0].Should().Be(TakenId);
        var minted = await _preferences.GetAsync<string?>(InstallationIdKey, null, TestContext.Current.CancellationToken);
        minted.Should().NotBeNullOrWhiteSpace().And.NotBe(TakenId, "the conflicting id must be replaced");
        _handler.InstallationIds[1].Should().Be(minted, "the retry uses the id that was persisted");
    }

    [Fact]
    public async Task RegisterAsync_WhenTheRetryAlsoConflicts_GivesUpAfterOneRetry()
    {
        await _preferences.SetAsync(InstallationIdKey, TakenId, TestContext.Current.CancellationToken);
        _handler.Responses.Enqueue(HttpStatusCode.Conflict);
        _handler.Responses.Enqueue(HttpStatusCode.Conflict);
        _handler.Responses.Enqueue(HttpStatusCode.NoContent);

        var registered = await _sut.RegisterAsync(TestContext.Current.CancellationToken);

        registered.Should().BeFalse();
        _handler.InstallationIds.Should().HaveCount(2, "the client retries exactly once");
    }

    [Fact]
    public async Task RegisterAsync_WhenTheServerRejectsForAnotherReason_KeepsTheInstallationId()
    {
        await _preferences.SetAsync(InstallationIdKey, TakenId, TestContext.Current.CancellationToken);
        _handler.Responses.Enqueue(HttpStatusCode.BadRequest);

        var registered = await _sut.RegisterAsync(TestContext.Current.CancellationToken);

        registered.Should().BeFalse();
        _handler.InstallationIds.Should().ContainSingle();
        var stored = await _preferences.GetAsync<string?>(InstallationIdKey, null, TestContext.Current.CancellationToken);
        stored.Should().Be(TakenId);
    }

    // G26-7: a registration still in flight at sign-out (a Firebase OnNewToken pass) used to PUT
    // after the logout DELETE, leaving a live device row bound to the signed-out user.
    [Fact]
    public async Task UnregisterAsync_WaitsForARegistrationInFlight_SoTheDeleteComesLast()
    {
        await _preferences.SetAsync(InstallationIdKey, TakenId, TestContext.Current.CancellationToken);
        var tokenGate = new TaskCompletionSource<PushDeviceToken?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _tokenProvider.Setup(x => x.GetTokenAsync(It.IsAny<CancellationToken>())).Returns(tokenGate.Task);
        _handler.Responses.Enqueue(HttpStatusCode.NoContent);
        _handler.Responses.Enqueue(HttpStatusCode.NoContent);

        var register = _sut.RegisterAsync(TestContext.Current.CancellationToken);
        var unregister = _sut.UnregisterAsync(TestContext.Current.CancellationToken);
        await Task.WhenAny(unregister, Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken));

        unregister.IsCompleted.Should().BeFalse("the delete waits for the registration that holds the lock");
        _handler.Methods.Should().BeEmpty();

        tokenGate.SetResult(Token);
        (await register).Should().BeTrue();
        await unregister;

        _handler.Methods.Should().Equal(HttpMethod.Put, HttpMethod.Delete);
        _handler.DeletedPaths.Should().Equal($"/Notifications/Devices/{TakenId}");
    }

    // DEV-1: the interactive permission prompt runs outside the lock, so a user still reading the
    // dialog never stops sign-out from deleting the server row.
    [Fact]
    public async Task UnregisterAsync_WhileThePermissionPromptIsOpen_DeletesWithoutWaiting()
    {
        await _preferences.SetAsync(InstallationIdKey, TakenId, TestContext.Current.CancellationToken);
        var prompt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _tokenProvider.Setup(x => x.RequestPermissionAsync(It.IsAny<CancellationToken>())).Returns(prompt.Task);
        _handler.Responses.Enqueue(HttpStatusCode.NoContent);

        var register = _sut.RegisterAsync(TestContext.Current.CancellationToken);
        await _sut.UnregisterAsync(TestContext.Current.CancellationToken);

        register.IsCompleted.Should().BeFalse("the prompt is still open and has no time bound");
        _handler.Methods.Should().Equal(HttpMethod.Delete);
        _tokenProvider.Verify(x => x.GetTokenAsync(It.IsAny<CancellationToken>()), Times.Never());

        // Queue the PUT's answer BEFORE releasing the prompt: the registration resumes on another
        // thread at SetResult and can reach the handler before a later Enqueue runs.
        _handler.Responses.Enqueue(HttpStatusCode.NoContent);
        prompt.SetResult();
        (await register).Should().BeTrue();
    }

    // DEV-1: a registration stuck inside the lock must not stop sign-out from deleting the stored
    // installation; after the bounded wait the DELETE goes out without the lock.
    [Fact]
    public async Task UnregisterAsync_WhenARegistrationHoldsTheLockPastTheBound_StillDeletesTheStoredId()
    {
        await _preferences.SetAsync(InstallationIdKey, TakenId, TestContext.Current.CancellationToken);
        var neverCompletes = new TaskCompletionSource<PushDeviceToken?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _tokenProvider.Setup(x => x.GetTokenAsync(It.IsAny<CancellationToken>())).Returns(neverCompletes.Task);
        _handler.Responses.Enqueue(HttpStatusCode.NoContent);
        using var sut = CreateSut(TimeSpan.FromMilliseconds(50));

        var register = sut.RegisterAsync(TestContext.Current.CancellationToken);
        await sut.UnregisterAsync(TestContext.Current.CancellationToken);

        _handler.Methods.Should().Equal(HttpMethod.Delete);
        _handler.DeletedPaths.Should().Equal($"/Notifications/Devices/{TakenId}");
        register.IsCompleted.Should().BeFalse();

        // The stuck pass still owns the lock and releases it normally once the token arrives.
        neverCompletes.SetResult(null);
        (await register).Should().BeFalse();
    }

    [Fact]
    public async Task RegisterAsync_RequestsPermissionBeforeFetchingTheToken()
    {
        var order = new List<string>();
        _tokenProvider.Setup(x => x.RequestPermissionAsync(It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("permission"))
            .Returns(Task.CompletedTask);
        _tokenProvider.Setup(x => x.GetTokenAsync(It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("token"))
            .ReturnsAsync((PushDeviceToken?)null);

        var registered = await _sut.RegisterAsync(TestContext.Current.CancellationToken);

        registered.Should().BeFalse();
        order.Should().Equal("permission", "token");
    }

    // A refused DELETE leaves a live device row on the server, so the device keeps getting the
    // signed-out user's notifications: the log is the only trace of it.
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task UnregisterAsync_WhenTheServerRefusesTheDelete_LogsOneWarningWithTheStatus(HttpStatusCode status)
    {
        await _preferences.SetAsync(InstallationIdKey, TakenId, TestContext.Current.CancellationToken);
        _handler.Responses.Enqueue(status);

        var unregister = () => _sut.UnregisterAsync(TestContext.Current.CancellationToken);

        await unregister.Should().NotThrowAsync("sign-out goes on whatever the server answers");
        _handler.Methods.Should().Equal(HttpMethod.Delete);
        _logger.Warnings.Should().ContainSingle()
            .Which.Should().Contain(((int)status).ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task UnregisterAsync_WhenTheRowIsGone_LogsNoWarning()
    {
        await _preferences.SetAsync(InstallationIdKey, TakenId, TestContext.Current.CancellationToken);
        _handler.Responses.Enqueue(HttpStatusCode.NoContent);

        await _sut.UnregisterAsync(TestContext.Current.CancellationToken);

        _handler.Methods.Should().Equal(HttpMethod.Delete);
        _logger.Warnings.Should().BeEmpty();
    }

    private MauiPushRegistrationService CreateSut(TimeSpan unregisterLockWait)
    {
        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory
            .Setup(x => x.CreateClient("APIClient"))
            .Returns(() => new HttpClient(_handler, disposeHandler: false) { BaseAddress = new Uri("https://api.test/") });
        return new MauiPushRegistrationService(
            _tokenProvider.Object,
            httpClientFactory.Object,
            _preferences,
            NullLogger<MauiPushRegistrationService>.Instance)
        {
            UnregisterLockWait = unregisterLockWait,
        };
    }

    public void Dispose()
    {
        _sut.Dispose();
        _handler.Dispose();
    }

    private sealed class CapturingLogger : ILogger<MauiPushRegistrationService>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public Queue<HttpStatusCode> Responses { get; } = new();

        public List<string?> InstallationIds { get; } = [];

        public List<HttpMethod> Methods { get; } = [];

        public List<string> DeletedPaths { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Methods.Add(request.Method);
            if (request.Method == HttpMethod.Delete)
            {
                DeletedPaths.Add(request.RequestUri!.AbsolutePath);
            }
            else
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var document = JsonDocument.Parse(body);
                InstallationIds.Add(document.RootElement.GetProperty("installationId").GetString());
            }

            return new HttpResponseMessage(Responses.Count > 0 ? Responses.Dequeue() : HttpStatusCode.InternalServerError);
        }
    }
}
