using AwesomeAssertions;
using MMCA.Common.UI.Maui.Capabilities.DeviceStorage;

namespace MMCA.Common.UI.Tests.Services.Capabilities.DeviceStorage;

/// <summary>
/// Tests for <see cref="MauiLocalCacheStore"/>. The class ships in the MAUI-TFM package, which no
/// net10.0 test project can reference, but it uses no MAUI API (the registration supplies the app data
/// folder), so the test project compiles the one source file directly. Each test runs over its own
/// temp folder.
/// </summary>
public sealed class MauiLocalCacheStoreTests : IDisposable
{
    private static readonly string[] Queue = ["first", "second"];
    private static readonly string[] Replacement = ["replacement"];
    private static readonly string[] Only = ["only"];

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mmca-cache-tests-" + Guid.NewGuid().ToString("N"));
    private readonly MauiLocalCacheStore _sut;

    public MauiLocalCacheStoreTests() => _sut = new MauiLocalCacheStore(_directory, new InMemoryKeyStore());

    [Fact]
    public async Task SetThenGet_RoundTripsTheDocument_CreatingTheFolderOnFirstWrite()
    {
        Directory.Exists(_directory).Should().BeFalse();

        await _sut.SetAsync("mmca.offline-writes", Queue, TestContext.Current.CancellationToken);

        (await _sut.GetAsync<string[]>("mmca.offline-writes", TestContext.Current.CancellationToken))
            .Should().Equal(Queue);
    }

    [Fact]
    public async Task Get_WhenNothingIsStored_ReturnsDefault() =>
        (await _sut.GetAsync<string[]>("absent", TestContext.Current.CancellationToken)).Should().BeNull();

    // G26-2: a cancelled (or killed) write used to truncate the document in place, and the offline
    // write queue keeps every pending write in that one document.
    [Fact]
    public async Task Set_WhenTheWriteIsCancelled_KeepsThePreviousDocumentAndLeavesNoTempFile()
    {
        await _sut.SetAsync("mmca.offline-writes", Queue, TestContext.Current.CancellationToken);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => _sut.SetAsync("mmca.offline-writes", Replacement, cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>("a caller's cancellation is not swallowed");
        (await _sut.GetAsync<string[]>("mmca.offline-writes", TestContext.Current.CancellationToken))
            .Should().Equal(Queue);
        Directory.EnumerateFiles(_directory).Should().ContainSingle("the temp file of the cancelled write is removed");
    }

    [Fact]
    public async Task Set_WhenTheDocumentCannotBeReplaced_IsBestEffortAndLeavesNoTempFile()
    {
        // A folder squatting on the document's name makes the final rename fail.
        Directory.CreateDirectory(Path.Combine(_directory, MauiLocalCacheStore.ToFileName("blocked")));

        var act = () => _sut.SetAsync("blocked", Queue, TestContext.Current.CancellationToken);

        await act.Should().NotThrowAsync();
        Directory.EnumerateFiles(_directory).Should().BeEmpty();
    }

    [Fact]
    public async Task Get_WhenTheDocumentIsUnreadable_ReturnsDefault()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(
            Path.Combine(_directory, MauiLocalCacheStore.ToFileName("torn")), "[\"fir", TestContext.Current.CancellationToken);

        (await _sut.GetAsync<string[]>("torn", TestContext.Current.CancellationToken)).Should().BeNull();
    }

    [Fact]
    public async Task Overwrite_ReplacesTheDocument()
    {
        await _sut.SetAsync("key", Queue, TestContext.Current.CancellationToken);
        await _sut.SetAsync("key", Only, TestContext.Current.CancellationToken);

        (await _sut.GetAsync<string[]>("key", TestContext.Current.CancellationToken)).Should().Equal("only");
        Directory.EnumerateFiles(_directory).Should().ContainSingle();
    }

    [Theory]
    [InlineData("mmca.offline-writes", "mmca.offline-writes.json")]
    [InlineData("auth.oauth-flow", "auth.oauth-flow.json")]
    [InlineData("a:b", "a_3ab.json")]
    [InlineData("a_b", "a_5fb.json")]
    [InlineData("Ab", "_41b.json")]
    [InlineData("café", "caf_c3_a9.json")]
    public void ToFileName_KeepsSafeCharactersAndEscapesTheRest(string key, string expected) =>
        MauiLocalCacheStore.ToFileName(key).Should().Be(expected);

    // G26-2: the old filter mapped every other character to '_', so "a:b" and "a_b" shared a file,
    // and a case-insensitive file system merged keys that differ only by case.
    [Fact]
    public async Task DistinctKeys_NeverShareADocument()
    {
        string[] keys = ["a:b", "a_b", "a/b", "A:b", "a:B"];
        foreach (var key in keys)
        {
            await _sut.SetAsync(key, key, TestContext.Current.CancellationToken);
        }

        foreach (var key in keys)
        {
            (await _sut.GetAsync<string>(key, TestContext.Current.CancellationToken)).Should().Be(key);
        }

        Directory.EnumerateFiles(_directory).Should().HaveCount(keys.Length);
    }

    [Fact]
    public async Task Remove_DeletesOnlyThatKey()
    {
        await _sut.SetAsync("keep", Queue, TestContext.Current.CancellationToken);
        await _sut.SetAsync("drop", Queue, TestContext.Current.CancellationToken);

        await _sut.RemoveAsync("drop", TestContext.Current.CancellationToken);
        await _sut.RemoveAsync("never-stored", TestContext.Current.CancellationToken);

        (await _sut.GetAsync<string[]>("drop", TestContext.Current.CancellationToken)).Should().BeNull();
        (await _sut.GetAsync<string[]>("keep", TestContext.Current.CancellationToken)).Should().Equal(Queue);
    }

    [Fact]
    public async Task Clear_DeletesEveryDocument()
    {
        await _sut.SetAsync("one", Queue, TestContext.Current.CancellationToken);
        await _sut.SetAsync("two", Queue, TestContext.Current.CancellationToken);

        await _sut.ClearAsync(TestContext.Current.CancellationToken);

        Directory.Exists(_directory).Should().BeFalse();
        (await _sut.GetAsync<string[]>("one", TestContext.Current.CancellationToken)).Should().BeNull();
        await _sut.ClearAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public void Constructor_RequiresAFolder() =>
        FluentActions.Invoking(() => new MauiLocalCacheStore(" ", new InMemoryKeyStore())).Should().Throw<ArgumentException>();

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    /// <summary>A key store that already holds a key, as on every run after the first.</summary>
    private sealed class InMemoryKeyStore : ILocalCacheKeyStore
    {
        private byte[]? _key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

        public Task<byte[]?> ReadAsync() => Task.FromResult(_key);

        public Task<bool> WriteAsync(byte[] key)
        {
            _key = key;
            return Task.FromResult(true);
        }

        public Task DeleteAsync()
        {
            _key = null;
            return Task.CompletedTask;
        }
    }
}
