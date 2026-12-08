using AwesomeAssertions;
using MMCA.Common.UI.Maui.Capabilities.Files;
using MMCA.Common.UI.Services.Auth.Transitions;
using MMCA.Common.UI.Services.Capabilities.Interop;
using Moq;

namespace MMCA.Common.UI.Tests.Services.Capabilities.Files;

/// <summary>
/// The native sensitive file hand-off (G25-4, L162/L247): the full personal-data export is staged in
/// the head's own dedicated temp folder, emptied of every earlier file before the write, then handed
/// to the share sheet and never deleted after it; the app-start purge removes the folder. Both types
/// ship in the MAUI-TFM package but use no MAUI API, so the test project compiles them as linked
/// source (see the csproj).
/// </summary>
public sealed class MauiSensitiveFileSaverTests : IDisposable
{
    private static readonly byte[] Payload = "{\"user\":42}"u8.ToArray();

    // Unique per test instance, so parallel tests never share (or purge) one another's folder.
    private readonly SensitiveFileStagingFolder _folder = new($"mmca-tests-{Guid.NewGuid():N}");
    private readonly Mock<IShareService> _share = new();
    private string? _sharedPath;

    public MauiSensitiveFileSaverTests() =>
        _share
            .Setup(x => x.ShareFileAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string path, string _, CancellationToken _) => _sharedPath = path)
            .ReturnsAsync(true);

    public void Dispose() => _folder.Purge();

    [Fact]
    public async Task SaveAsync_StagesInTheHeadsFolder_PurgesThePreviousExport_AndShares()
    {
        Directory.CreateDirectory(_folder.FolderPath);
        var stalePath = Path.Combine(_folder.FolderPath, "stale-previous-export.json");
        await File.WriteAllTextAsync(stalePath, "{}");
        var saver = new MauiSensitiveFileSaver(_share.Object, _folder);

        var presented = await saver.SaveAsync("user-data-42.json", "application/json", Payload, "My data");

        presented.Should().BeTrue();
        _sharedPath.Should().Be(Path.Combine(_folder.FolderPath, "user-data-42.json"));
        (await File.ReadAllBytesAsync(_sharedPath!)).Should().Equal(Payload);
        File.Exists(stalePath).Should().BeFalse("the previous staged export is purged before the new one is written");
        File.Exists(Path.Combine(Path.GetTempPath(), "user-data-42.json")).Should().BeFalse("nothing is staged at the temp root");
        _share.Verify(x => x.ShareFileAsync("My data", _sharedPath!, "application/json", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SaveAsync_ReducesTheFileNameSoItCannotLeaveTheFolder()
    {
        var saver = new MauiSensitiveFileSaver(_share.Object, _folder);

        await saver.SaveAsync("../../user-data-42.json", "application/json", Payload, "My data");

        Path.GetDirectoryName(_sharedPath).Should().Be(_folder.FolderPath);
    }

    [Fact]
    public async Task SaveAsync_WhenNoShareSheetAccepts_ReportsFalseAndKeepsTheStagedFile()
    {
        _share
            .Setup(x => x.ShareFileAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var saver = new MauiSensitiveFileSaver(_share.Object, _folder);

        var presented = await saver.SaveAsync("user-data-42.json", "application/json", Payload, "My data");

        presented.Should().BeFalse();
        File.Exists(Path.Combine(_folder.FolderPath, "user-data-42.json")).Should().BeTrue("only the next stage or the app-start purge removes it");
    }

    [Fact]
    public async Task SaveAsync_FileNameWithNothingUsable_ThrowsBeforeWritingOrSharing()
    {
        var saver = new MauiSensitiveFileSaver(_share.Object, _folder);

        await FluentActions.Invoking(() => saver.SaveAsync("..", "application/json", Payload, "My data"))
            .Should().ThrowAsync<ArgumentException>();

        Directory.Exists(_folder.FolderPath).Should().BeFalse();
        _share.VerifyNoOtherCalls();
    }

    // Run 22 O-11 (D14): Android calendar apps register only VIEW for text/calendar, so the share sheet
    // offered none of them. A calendar file is opened for viewing first, and shared only when that fails.
    [Theory]
    [InlineData("text/calendar")]
    [InlineData("text/calendar; charset=utf-8")]
    [InlineData("TEXT/Calendar")]
    public async Task SaveAsync_ACalendarFile_IsOpenedForViewing_NotShared(string contentType)
    {
        var viewer = new Mock<IStagedFileViewer>();
        viewer
            .Setup(x => x.TryViewAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var saver = new MauiSensitiveFileSaver(_share.Object, _folder, viewer.Object);

        var presented = await saver.SaveAsync("session.ics", contentType, Payload, "Add to calendar");

        presented.Should().BeTrue();
        viewer.Verify(x => x.TryViewAsync("Add to calendar", Path.Combine(_folder.FolderPath, "session.ics"), contentType, It.IsAny<CancellationToken>()), Times.Once);
        _share.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SaveAsync_ACalendarFileNoAppOpens_FallsBackToTheShareSheet()
    {
        var viewer = new Mock<IStagedFileViewer>();
        viewer
            .Setup(x => x.TryViewAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var saver = new MauiSensitiveFileSaver(_share.Object, _folder, viewer.Object);

        var presented = await saver.SaveAsync("session.ics", "text/calendar", Payload, "Add to calendar");

        presented.Should().BeTrue();
        _share.Verify(x => x.ShareFileAsync("Add to calendar", Path.Combine(_folder.FolderPath, "session.ics"), "text/calendar", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SaveAsync_AnyOtherContentType_IsSharedWithoutViewing()
    {
        var viewer = new Mock<IStagedFileViewer>();
        var saver = new MauiSensitiveFileSaver(_share.Object, _folder, viewer.Object);

        await saver.SaveAsync("user-data-42.json", "application/json", Payload, "My data");

        viewer.VerifyNoOtherCalls();
        _share.Verify(x => x.ShareFileAsync("My data", It.IsAny<string>(), "application/json", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Purge_RemovesTheFolderAndEverythingStagedInIt()
    {
        await _folder.StageAsync("user-data-42.json", Payload);

        _folder.Purge();

        Directory.Exists(_folder.FolderPath).Should().BeFalse();
    }

    // DEV-5: the staged export must not outlive the account that made it while the process stays alive.
    [Theory]
    [InlineData(IdentityTransition.SignedIn)]
    [InlineData(IdentityTransition.SignedOut)]
    [InlineData(IdentityTransition.SessionEnded)]
    public async Task TransitionParticipant_OnEveryIdentityTransition_PurgesTheFolder(IdentityTransition transition)
    {
        await _folder.StageAsync("user-data-42.json", Payload);
        var participant = new SensitiveFileStagingTransitionParticipant(_folder);

        await participant.OnIdentityTransitionAsync(transition, CancellationToken.None);

        Directory.Exists(_folder.FolderPath).Should().BeFalse();
    }

    [Fact]
    public async Task TransitionParticipant_WhenNothingWasStaged_DoesNotThrow()
    {
        var participant = new SensitiveFileStagingTransitionParticipant(_folder);

        await FluentActions.Awaiting(() => participant.OnIdentityTransitionAsync(IdentityTransition.SignedOut, CancellationToken.None))
            .Should().NotThrowAsync();
    }

    [Fact]
    public void Purge_WhenNothingWasStaged_DoesNotThrow() =>
        FluentActions.Invoking(_folder.Purge).Should().NotThrow();

    [Fact]
    public void Folder_KeepsTheHeadsOwnName_UnderTheTempDirectory()
    {
        var folder = new SensitiveFileStagingFolder("mmca-store-exports");

        folder.FolderName.Should().Be("mmca-store-exports");
        folder.FolderPath.Should().Be(Path.Combine(Path.GetTempPath(), "mmca-store-exports"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../mmca-exports")]
    [InlineData("exports/mmca")]
    [InlineData(" mmca-exports")]
    public void Folder_NotABareFolderName_Throws(string folderName) =>
        FluentActions.Invoking(() => new SensitiveFileStagingFolder(folderName))
            .Should().Throw<ArgumentException>();
}
