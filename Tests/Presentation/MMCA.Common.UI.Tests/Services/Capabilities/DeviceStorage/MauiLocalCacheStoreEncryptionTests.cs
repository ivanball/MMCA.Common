using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using MMCA.Common.UI.Maui.Capabilities.DeviceStorage;

namespace MMCA.Common.UI.Tests.Services.Capabilities.DeviceStorage;

/// <summary>
/// At-rest protection of <see cref="MauiLocalCacheStore"/>: documents are AES-256-GCM sealed under a
/// random key held outside the cache folder, created on first use; sign-out removes documents and key;
/// plaintext documents from earlier versions (the offline write queue included) are moved into the
/// encrypted store. The platform secure storage and the backup exclusion are device-only; here the key
/// store is an in-memory double and each test runs over its own temp folders.
/// </summary>
public sealed class MauiLocalCacheStoreEncryptionTests : IDisposable
{
    private const string Marker = "plaintext-marker-7f3a";
    private const string QueueKey = "mmca.offline-writes";

    private static readonly string[] Queue = [Marker + "-first", Marker + "-second"];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "mmca-cache-enc-tests-" + Guid.NewGuid().ToString("N"));

    private string CacheDirectory => Path.Combine(_root, "no-backup", MauiLocalCacheStore.FolderName);

    private string LegacyDirectory => Path.Combine(_root, "app-data", MauiLocalCacheStore.FolderName);

    [Fact]
    public async Task Set_WritesBytesThatAreNotTheJson()
    {
        var sut = new MauiLocalCacheStore(CacheDirectory, new InMemoryKeyStore());

        await sut.SetAsync(QueueKey, Queue, TestContext.Current.CancellationToken);

        var bytes = await File.ReadAllBytesAsync(DocumentPath(QueueKey), TestContext.Current.CancellationToken);
        var json = JsonSerializer.SerializeToUtf8Bytes(Queue);
        bytes.AsSpan().IndexOf(json).Should().Be(-1, "the JSON must not be stored as is");
        bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Marker)).Should().Be(-1, "no plaintext value may be visible in the file");
        IsJson(bytes).Should().BeFalse();
        (await sut.GetAsync<string[]>(QueueKey, TestContext.Current.CancellationToken)).Should().Equal(Queue);
    }

    [Fact]
    public async Task Set_SealsWithAes256GcmUnderTheStoredKey()
    {
        var keyStore = new InMemoryKeyStore();
        var sut = new MauiLocalCacheStore(CacheDirectory, keyStore);

        await sut.SetAsync(QueueKey, Queue, TestContext.Current.CancellationToken);

        // Open the document independently with the key the store keeps, in the documented layout
        // [format][12-byte nonce][16-byte tag][ciphertext], file name as associated data.
        var key = keyStore.Key;
        key.Should().NotBeNull().And.HaveCount(32, "AES-256 takes a 32-byte key");
        var sealedDocument = await File.ReadAllBytesAsync(DocumentPath(QueueKey), TestContext.Current.CancellationToken);
        var plaintext = new byte[sealedDocument.Length - 29];
        using (var aes = new AesGcm(key!, 16))
        {
            aes.Decrypt(
                sealedDocument.AsSpan(1, 12),
                sealedDocument.AsSpan(29),
                sealedDocument.AsSpan(13, 16),
                plaintext,
                Encoding.UTF8.GetBytes(MauiLocalCacheStore.ToFileName(QueueKey)));
        }

        JsonSerializer.Deserialize<string[]>(plaintext).Should().Equal(Queue);
    }

    [Fact]
    public async Task Set_EachWriteUsesAFreshNonce()
    {
        var sut = new MauiLocalCacheStore(CacheDirectory, new InMemoryKeyStore());

        await sut.SetAsync(QueueKey, Queue, TestContext.Current.CancellationToken);
        var first = await File.ReadAllBytesAsync(DocumentPath(QueueKey), TestContext.Current.CancellationToken);
        await sut.SetAsync(QueueKey, Queue, TestContext.Current.CancellationToken);
        var second = await File.ReadAllBytesAsync(DocumentPath(QueueKey), TestContext.Current.CancellationToken);

        first.Should().NotEqual(second, "the same value sealed twice must not produce the same bytes");
    }

    [Fact]
    public async Task Key_IsCreatedOnFirstUse_AndKeptOutsideTheCacheFolder()
    {
        var keyStore = new InMemoryKeyStore(initialKey: null);
        var sut = new MauiLocalCacheStore(CacheDirectory, keyStore);

        await sut.SetAsync(QueueKey, Queue, TestContext.Current.CancellationToken);

        keyStore.Key.Should().NotBeNull().And.HaveCount(32);
        keyStore.Writes.Should().Be(1);
        Directory.EnumerateFiles(CacheDirectory).Should().ContainSingle("the folder holds the document and no key file");
        var bytes = await File.ReadAllBytesAsync(DocumentPath(QueueKey), TestContext.Current.CancellationToken);
        bytes.AsSpan().IndexOf(keyStore.Key!).Should().Be(-1, "the key never lands next to the documents");
    }

    [Fact]
    public async Task Key_IsReusedAcrossStoreInstances()
    {
        var keyStore = new InMemoryKeyStore(initialKey: null);
        await new MauiLocalCacheStore(CacheDirectory, keyStore).SetAsync(QueueKey, Queue, TestContext.Current.CancellationToken);

        var reopened = new MauiLocalCacheStore(CacheDirectory, keyStore);

        (await reopened.GetAsync<string[]>(QueueKey, TestContext.Current.CancellationToken)).Should().Equal(Queue);
        keyStore.Writes.Should().Be(1, "a key that is already stored is not replaced");
    }

    [Fact]
    public async Task Get_UnderAnotherKey_CannotReadTheDocument()
    {
        await new MauiLocalCacheStore(CacheDirectory, new InMemoryKeyStore()).SetAsync(QueueKey, Queue, TestContext.Current.CancellationToken);

        var other = new MauiLocalCacheStore(CacheDirectory, new InMemoryKeyStore());

        (await other.GetAsync<string[]>(QueueKey, TestContext.Current.CancellationToken)).Should().BeNull();
    }

    [Fact]
    public async Task Set_WhenNoKeyCanBeKept_WritesNothing()
    {
        var keyStore = new InMemoryKeyStore(initialKey: null) { RefuseWrites = true };
        var sut = new MauiLocalCacheStore(CacheDirectory, keyStore);

        await sut.SetAsync(QueueKey, Queue, TestContext.Current.CancellationToken);

        (Directory.Exists(CacheDirectory) && Directory.EnumerateFiles(CacheDirectory).Any())
            .Should().BeFalse("without a key nothing is written, never plaintext");
    }

    [Fact]
    public async Task Clear_OnSignOut_RemovesTheDocumentsAndTheKey()
    {
        var keyStore = new InMemoryKeyStore();
        var sut = new MauiLocalCacheStore(CacheDirectory, keyStore);
        await sut.SetAsync(QueueKey, Queue, TestContext.Current.CancellationToken);
        await sut.SetAsync("other", Queue, TestContext.Current.CancellationToken);

        await sut.ClearAsync(TestContext.Current.CancellationToken);

        Directory.Exists(CacheDirectory).Should().BeFalse();
        keyStore.Key.Should().BeNull();
        keyStore.Deletes.Should().Be(1);
    }

    [Fact]
    public async Task Clear_OnSignOut_AlsoRemovesTheEarlierFolder()
    {
        Directory.CreateDirectory(LegacyDirectory);
        await File.WriteAllTextAsync(Path.Combine(LegacyDirectory, "stray.bin"), "x", TestContext.Current.CancellationToken);
        var sut = new MauiLocalCacheStore(CacheDirectory, new InMemoryKeyStore(), LegacyDirectory);

        await sut.ClearAsync(TestContext.Current.CancellationToken);

        Directory.Exists(LegacyDirectory).Should().BeFalse();
    }

    [Fact]
    public async Task AfterClear_ANewWriteUsesANewKey_AndTheOldDocumentStaysUnreadable()
    {
        var keyStore = new InMemoryKeyStore();
        var sut = new MauiLocalCacheStore(CacheDirectory, keyStore);
        await sut.SetAsync(QueueKey, Queue, TestContext.Current.CancellationToken);
        var oldKey = keyStore.Key!.ToArray();
        var oldDocument = await File.ReadAllBytesAsync(DocumentPath(QueueKey), TestContext.Current.CancellationToken);

        await sut.ClearAsync(TestContext.Current.CancellationToken);
        await sut.SetAsync("fresh", Queue, TestContext.Current.CancellationToken);

        keyStore.Key.Should().NotBeNull().And.NotEqual(oldKey);
        Directory.CreateDirectory(CacheDirectory);
        await File.WriteAllBytesAsync(DocumentPath(QueueKey), oldDocument, TestContext.Current.CancellationToken);
        (await sut.GetAsync<string[]>(QueueKey, TestContext.Current.CancellationToken)).Should().BeNull();
    }

    // Orchestrator decision for D1: plaintext documents from earlier versions are moved into the
    // encrypted store (the offline write queue is user work), not dropped.
    [Fact]
    public async Task Migration_PlaintextQueueInTheEarlierFolder_IsMovedEncrypted_AndThePlaintextRemoved()
    {
        Directory.CreateDirectory(LegacyDirectory);
        var legacyFile = Path.Combine(LegacyDirectory, MauiLocalCacheStore.ToFileName(QueueKey));
        await File.WriteAllBytesAsync(legacyFile, JsonSerializer.SerializeToUtf8Bytes(Queue), TestContext.Current.CancellationToken);
        var sut = new MauiLocalCacheStore(CacheDirectory, new InMemoryKeyStore(initialKey: null), LegacyDirectory);

        var read = await sut.GetAsync<string[]>(QueueKey, TestContext.Current.CancellationToken);

        read.Should().Equal(Queue);
        File.Exists(legacyFile).Should().BeFalse("the plaintext copy is deleted once the sealed copy exists");
        Directory.Exists(LegacyDirectory).Should().BeFalse("the emptied earlier folder is removed");
        var bytes = await File.ReadAllBytesAsync(DocumentPath(QueueKey), TestContext.Current.CancellationToken);
        IsJson(bytes).Should().BeFalse();
        bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Marker)).Should().Be(-1);
    }

    // Same move when a key is already stored (narrows a failure of the test above to key creation).
    [Fact]
    public async Task Migration_PlaintextQueueInTheEarlierFolder_WithAKeyAlreadyStored_IsMovedEncrypted()
    {
        Directory.CreateDirectory(LegacyDirectory);
        var legacyFile = Path.Combine(LegacyDirectory, MauiLocalCacheStore.ToFileName(QueueKey));
        await File.WriteAllBytesAsync(legacyFile, JsonSerializer.SerializeToUtf8Bytes(Queue), TestContext.Current.CancellationToken);
        var sut = new MauiLocalCacheStore(CacheDirectory, new InMemoryKeyStore(), LegacyDirectory);

        var read = await sut.GetAsync<string[]>(QueueKey, TestContext.Current.CancellationToken);

        read.Should().Equal(Queue);
        File.Exists(legacyFile).Should().BeFalse();
    }

    // The first run of the new version on Windows: no key yet, plaintext in the same folder.
    [Fact]
    public async Task Migration_PlaintextDocumentInTheCurrentFolder_OnFirstRunWithNoKey_IsSealedInPlace()
    {
        Directory.CreateDirectory(CacheDirectory);
        await File.WriteAllBytesAsync(DocumentPath(QueueKey), JsonSerializer.SerializeToUtf8Bytes(Queue), TestContext.Current.CancellationToken);
        var sut = new MauiLocalCacheStore(CacheDirectory, new InMemoryKeyStore(initialKey: null));

        var read = await sut.GetAsync<string[]>(QueueKey, TestContext.Current.CancellationToken);

        read.Should().Equal(Queue);
        IsJson(await File.ReadAllBytesAsync(DocumentPath(QueueKey), TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task Migration_PlaintextDocumentInTheCurrentFolder_IsSealedInPlace()
    {
        Directory.CreateDirectory(CacheDirectory);
        await File.WriteAllBytesAsync(DocumentPath(QueueKey), JsonSerializer.SerializeToUtf8Bytes(Queue), TestContext.Current.CancellationToken);
        var sut = new MauiLocalCacheStore(CacheDirectory, new InMemoryKeyStore());

        var read = await sut.GetAsync<string[]>(QueueKey, TestContext.Current.CancellationToken);

        read.Should().Equal(Queue);
        var bytes = await File.ReadAllBytesAsync(DocumentPath(QueueKey), TestContext.Current.CancellationToken);
        IsJson(bytes).Should().BeFalse("no plaintext document survives the first access");
        bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Marker)).Should().Be(-1);
    }

    [Fact]
    public async Task Migration_PlaintextFileThatIsNotJson_IsDeleted()
    {
        Directory.CreateDirectory(LegacyDirectory);
        var legacyFile = Path.Combine(LegacyDirectory, MauiLocalCacheStore.ToFileName("torn"));
        await File.WriteAllTextAsync(legacyFile, "[\"" + Marker, TestContext.Current.CancellationToken);
        var sut = new MauiLocalCacheStore(CacheDirectory, new InMemoryKeyStore(), LegacyDirectory);

        (await sut.GetAsync<string[]>("torn", TestContext.Current.CancellationToken)).Should().BeNull();

        File.Exists(legacyFile).Should().BeFalse();
        File.Exists(DocumentPath("torn")).Should().BeFalse();
    }

    [Fact]
    public async Task Migration_WhenNoKeyCanBeKept_LeavesThePlaintextInPlace()
    {
        Directory.CreateDirectory(LegacyDirectory);
        var legacyFile = Path.Combine(LegacyDirectory, MauiLocalCacheStore.ToFileName(QueueKey));
        await File.WriteAllBytesAsync(legacyFile, JsonSerializer.SerializeToUtf8Bytes(Queue), TestContext.Current.CancellationToken);
        var sut = new MauiLocalCacheStore(CacheDirectory, new InMemoryKeyStore(initialKey: null) { RefuseWrites = true }, LegacyDirectory);

        await sut.GetAsync<string[]>(QueueKey, TestContext.Current.CancellationToken);

        File.Exists(legacyFile).Should().BeTrue("the queue is not lost when it cannot be sealed yet");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static bool IsJson(byte[] bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private string DocumentPath(string key) => Path.Combine(CacheDirectory, MauiLocalCacheStore.ToFileName(key));

    /// <summary>An in-memory stand-in for the platform secure storage.</summary>
    private sealed class InMemoryKeyStore(byte[]? initialKey) : ILocalCacheKeyStore
    {
        public InMemoryKeyStore()
            : this(RandomNumberGenerator.GetBytes(32))
        {
        }

        public byte[]? Key { get; private set; } = initialKey;

        public bool RefuseWrites { get; init; }

        public int Writes { get; private set; }

        public int Deletes { get; private set; }

        public Task<byte[]?> ReadAsync() => Task.FromResult(Key);

        public Task<bool> WriteAsync(byte[] key)
        {
            if (RefuseWrites)
            {
                return Task.FromResult(false);
            }

            Key = key;
            Writes++;
            return Task.FromResult(true);
        }

        public Task DeleteAsync()
        {
            Key = null;
            Deletes++;
            return Task.CompletedTask;
        }
    }
}
