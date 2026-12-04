namespace MMCA.Common.UI.Maui.Capabilities.DeviceStorage;

/// <summary>
/// Where <see cref="MauiLocalCacheStore"/> keeps its documents: a folder the platform leaves out of
/// device backups. Android uses the app's no-backup files folder, which Auto Backup never copies; iOS
/// and Mac Catalyst use a parent folder marked excluded from iCloud and computer backups (the parent,
/// because sign-out deletes the cache folder itself and a recreated folder would lose the mark).
/// Windows keeps the app data folder. The folder earlier versions used under the app data folder is
/// deleted when it is no longer the cache location, since it held the documents in plaintext.
/// </summary>
internal static class LocalCacheLocation
{
    /// <summary>Resolves the cache folder for this platform, preparing it as described above. Best effort.</summary>
    /// <returns>The folder to hand to <see cref="MauiLocalCacheStore"/>.</returns>
    public static string Resolve()
    {
        var legacy = Path.Combine(FileSystem.AppDataDirectory, MauiLocalCacheStore.FolderName);
        var directory = Path.Combine(GetNoBackupRoot(), MauiLocalCacheStore.FolderName);
        if (!string.Equals(directory, legacy, StringComparison.Ordinal))
        {
            DeleteQuietly(legacy);
        }

        return directory;
    }

#if ANDROID
    private static string GetNoBackupRoot() =>
        Android.App.Application.Context.NoBackupFilesDir?.AbsolutePath ?? FileSystem.AppDataDirectory;
#elif IOS || MACCATALYST
    private const string NoBackupFolderName = "mmca-no-backup";

    private static string GetNoBackupRoot()
    {
        var root = Path.Combine(FileSystem.AppDataDirectory, NoBackupFolderName);
        try
        {
            Directory.CreateDirectory(root);
            using var url = Foundation.NSUrl.FromFilename(root);
            using var excluded = Foundation.NSNumber.FromBoolean(true);
            url.SetResource(Foundation.NSUrl.IsExcludedFromBackupKey, excluded, out _);
        }
        catch (IOException)
        {
            // Best effort: the documents are sealed under a key that is not backed up either.
        }
        catch (UnauthorizedAccessException)
        {
            // Same disposition.
        }

        return root;
    }
#else
    private static string GetNoBackupRoot() => FileSystem.AppDataDirectory;
#endif

    private static void DeleteQuietly(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort; the store never reads this folder again.
        }
        catch (UnauthorizedAccessException)
        {
            // Same disposition.
        }
    }
}
