using MMCA.Common.UI.Services.Capabilities.Files;

namespace MMCA.Common.UI.Maui.Capabilities.Files;

/// <summary>
/// The dedicated temp sub-folder a MAUI head stages sensitive files in (the personal-data export)
/// before handing them to the share sheet. Its name is the head's own, supplied to
/// <c>UseMauiDeviceCapabilities</c>, so a head that already staged files under a given name keeps
/// purging them after adopting this type.
/// <para>
/// The folder is dedicated so it can be emptied wholesale: of every file before each write
/// (<see cref="StageAsync"/>), and entirely at app start and on every identity transition
/// (<see cref="Purge"/>, run by <c>SensitiveFileStagingPurgeInitializer</c> and
/// <see cref="SensitiveFileStagingTransitionParticipant"/>), so an export never followed by another
/// one outlives neither the app session nor the signed-in account. A staged file is never deleted after the share: Android's share
/// request returns when the intent launches, so a delete then would race the receiving app reading
/// the file.
/// </para>
/// </summary>
public sealed class SensitiveFileStagingFolder
{
    /// <summary>Initializes the folder under the platform temp directory.</summary>
    /// <param name="folderName">
    /// The head's staging folder name, for example <c>mmca-exports</c>: a single folder name, never a
    /// path, so it cannot point the purge at anything outside the temp directory.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="folderName"/> is empty or not a bare folder name.</exception>
    public SensitiveFileStagingFolder(string folderName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderName);
        if (!string.Equals(SafeFileName.Reduce(folderName), folderName, StringComparison.Ordinal))
        {
            throw new ArgumentException("The staging folder must be a single folder name, not a path.", nameof(folderName));
        }

        FolderName = folderName;
        FolderPath = Path.Combine(Path.GetTempPath(), folderName);
    }

    /// <summary>The head's staging folder name.</summary>
    public string FolderName { get; }

    /// <summary>The full path of the staging folder under the platform temp directory.</summary>
    public string FolderPath { get; }

    /// <summary>Deletes a folder and everything in it. Settable for tests, which hold the delete open.</summary>
    internal Action<string> DeleteFolder { get; init; } = static path => Directory.Delete(path, recursive: true);

    /// <summary>
    /// Empties the folder of every file (creating it when missing), then writes
    /// <paramref name="content"/> under <paramref name="fileName"/> inside it.
    /// </summary>
    /// <param name="fileName">The file name, reduced with <see cref="SafeFileName.Reduce"/>.</param>
    /// <param name="content">The file bytes.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The full path of the staged file.</returns>
    /// <exception cref="ArgumentException"><paramref name="fileName"/> has no usable file name.</exception>
    public async Task<string> StageAsync(string fileName, byte[] content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var safeName = SafeFileName.Reduce(fileName)
            ?? throw new ArgumentException("The file name has no usable file name left.", nameof(fileName));

        Directory.CreateDirectory(FolderPath);
        foreach (var stale in Directory.EnumerateFiles(FolderPath))
        {
            File.Delete(stale);
        }

        var filePath = Path.Combine(FolderPath, safeName);
        await File.WriteAllBytesAsync(filePath, content, cancellationToken).ConfigureAwait(false);
        return filePath;
    }

    /// <summary>
    /// Deletes the folder and everything in it. Best effort: a purge that fails leaves the folder
    /// for the next stage's own purge.
    /// </summary>
    public void Purge()
    {
        try
        {
            DeleteFolder(FolderPath);
        }
        catch (DirectoryNotFoundException)
        {
            // Nothing was staged.
        }
        catch (IOException)
        {
            // A file is still in use; the next stage purges the folder.
        }
        catch (UnauthorizedAccessException)
        {
            // Not removable right now; the next stage purges the folder.
        }
    }
}
