using AwesomeAssertions;
using MMCA.Common.UI.Maui.Capabilities.Files;
using MMCA.Common.UI.Services.Auth.Transitions;

namespace MMCA.Common.UI.Tests.Services.Capabilities.Files;

/// <summary>
/// The purge an identity transition starts, while the device is slow to delete: the caller is the UI
/// thread on sign-in and sign-out, so it gets its thread back at once, and a file staged after the
/// transition belongs to the next account and is never swept away by the late delete.
/// </summary>
public sealed class SensitiveFileStagingPurgeTests : IDisposable
{
    /// <summary>Only a test that fails waits this long.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly ManualResetEventSlim _deviceIsReady = new();
    private readonly TaskCompletionSource _deleting = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SensitiveFileStagingFolder _folder;
    private readonly SensitiveFileStagingTransitionParticipant _participant;

    public SensitiveFileStagingPurgeTests()
    {
        _folder = new($"mmca-tests-{Guid.NewGuid():N}")
        {
            DeleteFolder = path =>
            {
                _deleting.TrySetResult();
                _deviceIsReady.Wait(Ct);
                Directory.Delete(path, recursive: true);
            },
        };
        _participant = new(_folder);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _deviceIsReady.Set();
        _folder.Purge();
        _deviceIsReady.Dispose();
    }

    [Fact]
    public async Task ATransition_GivesTheCallerItsThreadBack_WhileTheDeleteRuns()
    {
        await _folder.StageAsync("user-data-42.json", "first"u8.ToArray(), Ct);

        var call = Transition();

        var returned = await Task.WhenAny(call, Task.Delay(Patience, Ct)) == call;
        _deviceIsReady.Set();
        await call.Unwrap();
        returned.Should().BeTrue("the caller is the UI thread, and the delete takes as long as the device needs");
        Directory.Exists(_folder.FolderPath).Should().BeFalse();
    }

    [Fact]
    public async Task ATransition_IsHeldNoLongerThanItsBound_ByADeleteThatDoesNotEnd()
    {
        await _folder.StageAsync("user-data-42.json", "first"u8.ToArray(), Ct);

        var transition = Task.Factory.StartNew(
            () => IdentityTransitionRunner.RunAsync([_participant], IdentityTransition.SignedOut, TimeSpan.FromMilliseconds(50), logger: null),
            Ct,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();

        var ended = await Task.WhenAny(transition, Task.Delay(Patience, Ct)) == transition;
        _deviceIsReady.Set();
        await transition;
        ended.Should().BeTrue("the runner bounds every participant");
    }

    [Fact]
    public async Task AFileStagedWhileTheDeleteRuns_IsKept()
    {
        await _folder.StageAsync("user-data-42.json", "first"u8.ToArray(), Ct);
        var purge = Transition();
        await _deleting.Task.WaitAsync(Patience, Ct);

        var staging = _folder.StageAsync("user-data-43.json", "second"u8.ToArray(), Ct);

        // The staging may finish at once or wait for the delete; both are right as long as the file is there.
        await Task.WhenAny(staging, Task.Delay(TimeSpan.FromMilliseconds(200), Ct));
        _deviceIsReady.Set();
        await purge.Unwrap();
        var path = await staging;
        File.Exists(path).Should().BeTrue("it was staged after the transition, for the account now signed in");
        (await File.ReadAllBytesAsync(path, Ct)).Should().Equal("second"u8.ToArray());
        Directory.EnumerateFiles(_folder.FolderPath).Should().ContainSingle("the earlier account's file is gone");
    }

    // Control: the purge is best effort, wherever it runs.
    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    public async Task ADeleteTheDeviceRefuses_DoesNotFailTheTransition(Type refusal)
    {
        var folder = new SensitiveFileStagingFolder($"mmca-tests-{Guid.NewGuid():N}")
        {
            DeleteFolder = _ => throw (Exception)Activator.CreateInstance(refusal)!,
        };
        var participant = new SensitiveFileStagingTransitionParticipant(folder);

        var transition = () => participant.OnIdentityTransitionAsync(IdentityTransition.SignedOut, Ct);

        await transition.Should().NotThrowAsync();
    }

    /// <summary>Calls the participant on a thread of its own, so a call that keeps its thread holds up no other test.</summary>
    private Task<Task> Transition() =>
        Task.Factory.StartNew(
            () => _participant.OnIdentityTransitionAsync(IdentityTransition.SignedOut, Ct),
            Ct,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
}
