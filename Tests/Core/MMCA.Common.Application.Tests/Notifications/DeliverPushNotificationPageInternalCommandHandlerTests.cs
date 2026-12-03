using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.Notifications.PushNotifications.UseCases.Send;
using MMCA.Common.Application.UseCases.Markers;
using MMCA.Common.Domain.Notifications.PushNotifications;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Notifications.PushNotifications;
using Moq;
using static MMCA.Common.Application.Tests.Notifications.PushDeliveryHarness;

namespace MMCA.Common.Application.Tests.Notifications;

/// <summary>
/// The paged fan-out behind every send (N1): inbox rows, the live and native legs, the outcome on the
/// notification row, the page walk and the re-run guard. The small-send cases pin the observable
/// result the single-request send used to produce.
/// </summary>
public class DeliverPushNotificationPageInternalCommandHandlerTests
{
    // -- A small send: one page, the same observable result as the former inline fan-out --
    [Fact]
    public async Task SmallSend_SendsOnceToEveryRecipient_AndEndsSent()
    {
        var harness = new PushDeliveryHarness();

        Result<PushNotificationDTO> result = await harness.SendAndDeliverAsync(CreateCommand());

        result.IsSuccess.Should().BeTrue();
        result.Value!.Status.Should().Be(nameof(PushNotificationStatus.Sent));
        harness.LiveSends.Should().ContainSingle().Which.Should().Equal(100, 101, 102);
        harness.LiveSender.Verify(
            x => x.SendToUsersAsync(It.IsAny<IEnumerable<UserIdentifierType>>(), "Test Title", "Test Body", null, It.IsAny<CancellationToken>()),
            Times.Once);
        harness.NativeSender.Verify(
            x => x.SendToUsersAsync(It.IsAny<IEnumerable<UserIdentifierType>>(), "Test Title", "Test Body", null, It.IsAny<CancellationToken>()),
            Times.Once);
        harness.Inbox.Should().HaveCount(3);
        harness.Scheduled.Should().ContainSingle("a page short of the page size is the last one");
    }

    [Fact]
    public async Task SmallSend_WhenTheLiveSendFails_EndsFailed_AndStillWritesTheInboxRows()
    {
        var harness = new PushDeliveryHarness();
        harness.LiveSender.Setup(x => x.SendToUsersAsync(
                It.IsAny<IEnumerable<UserIdentifierType>>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Dictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("SignalR connection failed"));

        Result<PushNotificationDTO> result = await harness.SendAndDeliverAsync(CreateCommand());

        result.IsSuccess.Should().BeTrue();
        result.Value!.Status.Should().Be(nameof(PushNotificationStatus.Failed));
        harness.Inbox.Should().HaveCount(3);
    }

    // A native sender that throws (a custom sender that has not moved to the outcome contract, say)
    // still cannot fail the inbox or the SignalR leg, and the alert's Warning still carries the exception.
    [Fact]
    public async Task WhenTheNativeSenderThrows_InboxAndSignalRLegsAreUnaffected()
    {
        var harness = new PushDeliveryHarness();
        harness.NativeSender.Setup(x => x.SendToUsersAsync(
                It.IsAny<IEnumerable<UserIdentifierType>>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Dictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Notification hub unreachable"));

        Result<PushNotificationDTO> result = await harness.SendAndDeliverAsync(CreateCommand());

        result.IsSuccess.Should().BeTrue();
        result.Value!.Status.Should().Be(nameof(PushNotificationStatus.Sent));
        harness.Inbox.Should().HaveCount(3);
        harness.LiveSends.Should().ContainSingle();
        result.Value.AndroidSent.Should().BeNull();
        result.Value.AppleSent.Should().BeNull();
        harness.Log.Should().ContainSingle(e => e.Level == LogLevel.Warning)
            .Which.Exception.Should().BeOfType<InvalidOperationException>();
    }

    // The four counts are stored, and the Warning the production alert reads (AppExceptions, message
    // "native (OS-level) delivery failed") is logged WITH the exception.
    [Fact]
    public async Task WhenANativeSendFailed_StoresTheFourCounts_AndLogsTheWarningWithTheException()
    {
        var apnsFailure = new InvalidOperationException("APNs rejected the send");
        var harness = new PushDeliveryHarness
        {
            NativeOutcome = NativePushOutcome.From(
                NativePushDeliveryUnit.Batch, androidSent: 3, androidFailed: 0, appleSent: 2, appleFailed: 1, apnsFailure),
        };

        Result<PushNotificationDTO> result = await harness.SendAndDeliverAsync(CreateCommand());

        (result.Value!.AndroidSent, result.Value.AndroidFailed, result.Value.AppleSent, result.Value.AppleFailed).Should().Be((3, 0, 2, 1));
        result.Value.NativeDeliveryUnit.Should().Be("Batch");
        result.Value.Status.Should().Be(nameof(PushNotificationStatus.Sent), "the native outcome never changes the overall status");
        var warning = harness.Log.Should().ContainSingle(e => e.Level == LogLevel.Warning).Subject;
        warning.Message.Should().Contain("native (OS-level) delivery failed");
        warning.Exception.Should().BeSameAs(apnsFailure);
    }

    [Fact]
    public async Task WhenEveryNativeSendSucceeded_StoresTheCounts_AndLogsNoWarning()
    {
        var harness = new PushDeliveryHarness
        {
            NativeOutcome = NativePushOutcome.From(
                NativePushDeliveryUnit.Batch, androidSent: 1, androidFailed: 0, appleSent: 1, appleFailed: 0, firstFailure: null),
        };

        Result<PushNotificationDTO> result = await harness.SendAndDeliverAsync(CreateCommand());

        (result.Value!.AndroidSent, result.Value.AndroidFailed, result.Value.AppleSent, result.Value.AppleFailed).Should().Be((1, 0, 1, 0));
        harness.Log.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task WhenNoNativeAdapterIsConfigured_LeavesTheCountsNull()
    {
        var harness = new PushDeliveryHarness { NativeOutcome = NativePushOutcome.None };

        Result<PushNotificationDTO> result = await harness.SendAndDeliverAsync(CreateCommand());

        // Null means not attempted.
        new[] { result.Value!.AndroidSent, result.Value.AndroidFailed, result.Value.AppleSent, result.Value.AppleFailed }
            .Should().AllSatisfy(count => count.Should().BeNull());
        result.Value.NativeDeliveryUnit.Should().BeNull();
        harness.Log.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    // FCM reports no per-platform counts. A failure is still recorded (the unit, no counts), so the
    // list can say "Phones: failed"; a full success has nothing to record and stays "-".
    [Theory]
    [InlineData(true, "Message")]
    [InlineData(false, null)]
    public async Task WithAnOutcomeWithoutPlatformCounts_RecordsTheUnitOnlyWhenItFailed(bool failed, string? expectedUnit)
    {
        var harness = new PushDeliveryHarness
        {
            NativeOutcome = new NativePushOutcome
            {
                Unit = NativePushDeliveryUnit.Message,
                FirstFailure = failed ? new InvalidOperationException("Quota exceeded") : null,
            },
        };

        Result<PushNotificationDTO> result = await harness.SendAndDeliverAsync(CreateCommand());

        result.Value!.NativeDeliveryUnit.Should().Be(expectedUnit);
        result.Value.AndroidSent.Should().BeNull();
        result.Value.AppleSent.Should().BeNull();
    }

    // OBS-7: the scope key travels in the live metadata under "scopeKey" (the client listener reads
    // the same key), so a client can leave another scope's notification out of its toast.
    [Fact]
    public async Task WithAScopedSend_CarriesTheScopeKeyInTheLiveMetadata()
    {
        var harness = new PushDeliveryHarness();

        await harness.SendAndDeliverAsync(CreateCommand(scopeKey: "event:2"));

        harness.LiveMetadata.Should().NotBeNull("the live leg must say which scope the notification belongs to");
        harness.LiveMetadata!.Should().ContainKey("scopeKey").WhoseValue.Should().Be("event:2");
    }

    // -- Paging --
    [Fact]
    public async Task ALargeSend_IsDeliveredOnePageAtATime_AndOnlyTheLastPageMarksItSent()
    {
        var harness = new PushDeliveryHarness(recipientCount: 5)
        {
            PageSize = 2,
            NativeOutcome = NativePushOutcome.From(
                NativePushDeliveryUnit.Batch, androidSent: 1, androidFailed: 0, appleSent: 0, appleFailed: 0, firstFailure: null),
        };

        Result<PushNotificationDTO> result = await harness.SendAndDeliverAsync(CreateCommand());

        harness.LiveSends.Should().HaveCount(3);
        harness.LiveSends[0].Should().Equal(100, 101);
        harness.LiveSends[1].Should().Equal(102, 103);
        harness.LiveSends[2].Should().Equal(104);
        harness.Scheduled.Select(c => c.AfterUserId).Should().Equal(null, 101, 103);
        harness.Inbox.Select(u => u.UserId).Should().Equal(100, 101, 102, 103, 104);
        result.Value!.Status.Should().Be(nameof(PushNotificationStatus.Sent));
        result.Value.AndroidSent.Should().Be(3, "each page's native counts add to the row");
        result.Value.RecipientCount.Should().Be(5);
    }

    [Fact]
    public async Task APageThatIsNotTheLast_LeavesTheNotificationPending()
    {
        var harness = new PushDeliveryHarness(recipientCount: 5) { PageSize = 2 };
        await harness.CreateSendHandler().HandleAsync(CreateCommand());

        Result result = await harness.CreatePageHandler().HandleAsync(harness.Scheduled[0]);

        result.IsSuccess.Should().BeTrue();
        harness.Notifications[0].Status.Should().Be(PushNotificationStatus.Pending);
        harness.Scheduled.Should().HaveCount(2);
    }

    [Fact]
    public async Task WhenTheRecipientsFillTheLastPageExactly_AnEmptyFinalPageEndsTheWalkWithoutSending()
    {
        var harness = new PushDeliveryHarness(recipientCount: 4) { PageSize = 2 };

        Result<PushNotificationDTO> result = await harness.SendAndDeliverAsync(CreateCommand());

        harness.Scheduled.Should().HaveCount(3);
        harness.LiveSends.Should().HaveCount(2, "the empty final page sends nothing");
        result.Value!.Status.Should().Be(nameof(PushNotificationStatus.Sent));
    }

    [Fact]
    public async Task AFailedLivePage_KeepsTheNotificationFailed_WhileLaterPagesStillDeliver()
    {
        var harness = new PushDeliveryHarness(recipientCount: 3) { PageSize = 2 };
        harness.LiveSender.SetupSequence(x => x.SendToUsersAsync(
                It.IsAny<IEnumerable<UserIdentifierType>>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Dictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("SignalR connection failed"))
            .Returns(Task.CompletedTask);

        Result<PushNotificationDTO> result = await harness.SendAndDeliverAsync(CreateCommand());

        result.Value!.Status.Should().Be(nameof(PushNotificationStatus.Failed));
        harness.Inbox.Should().HaveCount(3);
    }

    [Fact]
    public async Task ThePage_IsCutFromDistinctRecipientsInAscendingOrder()
    {
        var harness = new PushDeliveryHarness { Recipients = [7, 3, 7, 5] };

        await harness.SendAndDeliverAsync(CreateCommand());

        harness.LiveSends.Should().ContainSingle().Which.Should().Equal(3, 5, 7);
        harness.Inbox.Select(u => u.UserId).Should().Equal(3, 5, 7);
    }

    // M2: each page reads only its own keyset page from the provider, and the send counts through
    // the count member instead of loading the audience.
    [Fact]
    public async Task EachPage_ReadsOnlyItsKeysetPageFromTheProvider()
    {
        var harness = new PushDeliveryHarness(recipientCount: 5) { PageSize = 2 };

        Result<PushNotificationDTO> result = await harness.SendAndDeliverAsync(CreateCommand());

        harness.RecipientPageReads.Should().Equal((null, 2), (101, 2), (103, 2));
        harness.RecipientProvider.Verify(x => x.CountRecipientsAsync(It.IsAny<CancellationToken>()), Times.Once);
        result.Value!.RecipientCount.Should().Be(5);
    }

    // -- At-least-once safety --
    [Fact]
    public async Task ARerunOfACommittedPage_WritesSendsAndSchedulesNothing()
    {
        var harness = new PushDeliveryHarness(recipientCount: 3) { PageSize = 2 };
        await harness.CreateSendHandler().HandleAsync(CreateCommand());
        var firstPage = harness.Scheduled[0];
        var sut = harness.CreatePageHandler();
        await sut.HandleAsync(firstPage);
        int scheduledAfterFirstRun = harness.Scheduled.Count;

        Result rerun = await sut.HandleAsync(firstPage);

        rerun.IsSuccess.Should().BeTrue();
        harness.Inbox.Should().HaveCount(2, "no recipient gets a second inbox row");
        harness.LiveSends.Should().ContainSingle();
        harness.Scheduled.Should().HaveCount(scheduledAfterFirstRun, "the first run already queued the next page");
    }

    [Fact]
    public async Task ARerunOfTheFirstPage_AfterARecipientLeft_StillDoesNotDeliverAgain()
    {
        var harness = new PushDeliveryHarness(recipientCount: 3) { PageSize = 2 };
        await harness.CreateSendHandler().HandleAsync(CreateCommand());
        var sut = harness.CreatePageHandler();
        await sut.HandleAsync(harness.Scheduled[0]);
        harness.Recipients = [100, 102];

        await sut.HandleAsync(harness.Scheduled[0]);

        harness.Inbox.Select(u => u.UserId).Should().Equal(100, 101);
        harness.LiveSends.Should().ContainSingle();
    }

    [Fact]
    public async Task WhenTheNotificationNoLongerExists_CompletesWithoutDelivering()
    {
        var harness = new PushDeliveryHarness();

        Result result = await harness.CreatePageHandler().HandleAsync(new DeliverPushNotificationPageInternalCommand(42, AfterUserId: null));

        result.IsSuccess.Should().BeTrue();
        harness.Inbox.Should().BeEmpty();
        harness.LiveSends.Should().BeEmpty();
        harness.Scheduled.Should().BeEmpty();
    }

    [Fact]
    public async Task WhenTheNextPageCannotBeScheduled_ReturnsTheFailure_SoThePageRollsBackAndRetries()
    {
        var harness = new PushDeliveryHarness(recipientCount: 3) { PageSize = 2 };
        await harness.CreateSendHandler().HandleAsync(CreateCommand());
        var firstPage = harness.Scheduled[0];
        harness.Scheduler
            .Setup(x => x.ScheduleAsync(It.IsAny<IInternalCommand>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<Guid>(Error.Unexpected("InternalCommand.Write", "row could not be written")));

        Result result = await harness.CreatePageHandler().HandleAsync(firstPage);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be("InternalCommand.Write");
    }

    // -- NTF-2: a dead-lettered page marks its notification failed --
    [Fact]
    public async Task ADeadLetteredPage_MarksAPendingNotificationFailed_AndSaves()
    {
        var harness = new PushDeliveryHarness(recipientCount: 3) { PageSize = 2 };
        await harness.CreateSendHandler().HandleAsync(CreateCommand());
        harness.UnitOfWork.Invocations.Clear();

        await harness.CreateDeadLetterHandler().HandleAsync(
            harness.Scheduled[0],
            new InternalCommandDeadLetterNotice(Guid.NewGuid(), "attempts_exhausted", "page failed", 5));

        harness.Notifications[0].Status.Should().Be(PushNotificationStatus.Failed);
        harness.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
        harness.Log.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("dead-lettered", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADeadLetteredPage_OfANotificationAlreadyFailed_SavesNothing()
    {
        var harness = new PushDeliveryHarness(recipientCount: 3) { PageSize = 2 };
        await harness.CreateSendHandler().HandleAsync(CreateCommand());
        harness.Notifications[0].MarkAsFailed();
        harness.UnitOfWork.Invocations.Clear();

        await harness.CreateDeadLetterHandler().HandleAsync(
            harness.Scheduled[0],
            new InternalCommandDeadLetterNotice(Guid.NewGuid(), "attempts_exhausted", "page failed", 5));

        harness.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ADeadLetteredPage_OfADeletedNotification_DoesNothing()
    {
        var harness = new PushDeliveryHarness();

        Func<Task> handle = () => harness.CreateDeadLetterHandler().HandleAsync(
            new DeliverPushNotificationPageInternalCommand(42, null),
            new InternalCommandDeadLetterNotice(Guid.NewGuid(), "handler_missing", "no handler", 1));

        await handle.Should().NotThrowAsync();
        harness.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    // -- The command's contract --
    [Fact]
    public void TheCommand_IsATransactionalInternalCommand_WithAStableName()
    {
        typeof(DeliverPushNotificationPageInternalCommand).Should().Implement<IInternalCommand>();
        typeof(DeliverPushNotificationPageInternalCommand).Should().Implement<ITransactional>(
            "a page's inbox rows and the next page's schedule commit together");
        typeof(DeliverPushNotificationPageInternalCommand).GetCustomAttribute<InternalCommandNameAttribute>()!.Name
            .Should().Be("MMCA.Notifications.DeliverPushNotificationPage.v1");
    }
}
