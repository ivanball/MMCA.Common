using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Logging;

namespace MMCA.Common.UI.Services.Diagnostics;

/// <summary>
/// Options for the in-app diagnostics log registered by <c>AddInAppDiagnostics</c>: how many entries
/// the in-memory buffer keeps and the lowest level it records.
/// </summary>
public sealed class InAppDiagnosticsOptions
{
    /// <summary>The default number of entries kept: 500.</summary>
    public const int DefaultCapacity = 500;

    /// <summary>
    /// Gets or sets the number of entries the buffer keeps. When full, each new entry drops the
    /// oldest one. Defaults to <see cref="DefaultCapacity"/>.
    /// </summary>
    [Range(1, 100_000)]
    public int Capacity { get; set; } = DefaultCapacity;

    /// <summary>
    /// Gets or sets the lowest level recorded. Defaults to <see cref="LogLevel.Information"/>, so
    /// Debug and Trace never reach the buffer.
    /// </summary>
    public LogLevel MinimumLevel { get; set; } = LogLevel.Information;

    /// <summary>
    /// Gets or sets the full path of a small file on the device that keeps the last 20
    /// <see cref="LogLevel.Critical"/> entries, the level the unhandled-exception handlers log at.
    /// They are back in the log at the next start of the app; clearing the log deletes the file.
    /// Defaults to <see langword="null"/>: nothing is written. Use a folder the device does not back
    /// up to the cloud, such as the app's cache folder. Do not set it on a server.
    /// </summary>
    public string? CrashFilePath { get; set; }
}
