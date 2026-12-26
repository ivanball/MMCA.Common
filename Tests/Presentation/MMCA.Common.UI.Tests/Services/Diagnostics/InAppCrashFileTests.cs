using System.Globalization;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.UI.Services.Diagnostics;

namespace MMCA.Common.UI.Tests.Services.Diagnostics;

/// <summary>
/// The crash records of the in-app log: they are the entries written just before the app ends, so
/// they have to be there after a restart, which here is a second buffer over the same file.
/// </summary>
public sealed class InAppCrashFileTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2026, 12, 26, 15, 0, 0, TimeSpan.Zero);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "mmca-crash-" + Guid.NewGuid().ToString("N"));

    private string CrashFile => Path.Combine(_folder, "crashes.jsonl");

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public void ACrash_IsBackInTheLogAfterARestart_AndOtherEntriesAreNot()
    {
        var crash = new InAppLogEntry(At, LogLevel.Critical, "App.Crash", "Unhandled exception", "System.InvalidOperationException: boom");
        var before = CreateBuffer();
        before.Add(Entry(LogLevel.Error, "an error"));
        before.Add(crash);

        CreateBuffer().Snapshot().Should().Equal(crash);
    }

    [Fact]
    public void Clear_AlsoForgetsTheStoredCrashes()
    {
        var buffer = CreateBuffer();
        buffer.Add(Entry(LogLevel.Critical, "crash"));

        buffer.Clear();

        File.Exists(CrashFile).Should().BeFalse();
        CreateBuffer().Count.Should().Be(0);
    }

    [Fact]
    public void TheFile_KeepsOnlyTheNewestCrashes_AndShortensLongText()
    {
        var buffer = CreateBuffer();
        for (var i = 1; i <= CrashLogFile.MaxEntries + 3; i++)
        {
            buffer.Add(Entry(LogLevel.Critical, i.ToString(CultureInfo.InvariantCulture).PadRight(CrashLogFile.MaxTextLength + 50, 'x')));
        }

        var kept = CreateBuffer().Snapshot();

        kept.Should().HaveCount(CrashLogFile.MaxEntries);
        kept[0].Message.Should().StartWith("4x").And.HaveLength(CrashLogFile.MaxTextLength);
    }

    [Fact]
    public void ADamagedLine_IsSkipped()
    {
        CreateBuffer().Add(Entry(LogLevel.Critical, "crash"));
        File.AppendAllText(CrashFile, "{ not json");

        CreateBuffer().Snapshot().Select(e => e.Message).Should().Equal("crash");
    }

    [Fact]
    public void WhenTheFileCannotBeWritten_TheEntryStaysInMemory()
    {
        // A folder sits where the file should be.
        Directory.CreateDirectory(CrashFile);
        var buffer = CreateBuffer();

        buffer.Add(Entry(LogLevel.Critical, "crash"));

        buffer.Count.Should().Be(1);
    }

    [Fact]
    public void WithoutAPath_NothingIsWritten()
    {
        new InAppLogBuffer(Options.Create(new InAppDiagnosticsOptions())).Add(Entry(LogLevel.Critical, "crash"));

        Directory.Exists(_folder).Should().BeFalse();
    }

    private static InAppLogEntry Entry(LogLevel level, string message) => new(At, level, "App", message, null);

    private InAppLogBuffer CreateBuffer() => new(Options.Create(new InAppDiagnosticsOptions { CrashFilePath = CrashFile }));
}
