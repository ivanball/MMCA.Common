using AwesomeAssertions;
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
/// The send request: dedup, validation, the audit row and the first delivery page's schedule. The
/// fan-out itself (inbox rows, live and native legs) is covered by
/// <see cref="DeliverPushNotificationPageInternalCommandHandlerTests"/>.
/// </summary>
public class SendPushNotificationHandlerTests
{
    [Fact]
    public async Task HandleAsync_WithValidRequest_ReturnsAPendingDTO()
    {
        var harness = new PushDeliveryHarness();

        Result<PushNotificationDTO> result = await harness.CreateSendHandler().HandleAsync(CreateCommand());

        result.IsSuccess.Should().BeTrue();
        result.Value!.Title.Should().Be("Test Title");
        result.Value.Body.Should().Be("Test Body");
        result.Value.SentByUserId.Should().Be(1);
        result.Value.RecipientCount.Should().Be(3);
        result.Value.Status.Should().Be(nameof(PushNotificationStatus.Pending), "the last delivery page moves it to Sent");
    }

    // N1: the request writes the audit row and queues the first page; it neither writes inbox rows
    // nor calls a sender, so no network call ever runs inside the send's transaction.
    [Fact]
    public async Task HandleAsync_WithValidRequest_SchedulesTheFirstPage_AndDeliversNothingInline()
    {
        var harness = new PushDeliveryHarness();

        await harness.CreateSendHandler().HandleAsync(CreateCommand());

        harness.Scheduled.Should().ContainSingle().Which.Should().Be(
            new DeliverPushNotificationPageInternalCommand(PushNotificationId: 0, AfterUserId: null));
        harness.Inbox.Should().BeEmpty();
        harness.LiveSends.Should().BeEmpty();
        harness.NativeSender.Verify(
            x => x.SendToUsersAsync(
                It.IsAny<IEnumerable<UserIdentifierType>>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Dictionary<string, string>?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        harness.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task HandleAsync_WhenTheFirstPageCannotBeScheduled_ReturnsTheFailure_SoTheTransactionRollsBack()
    {
        var harness = new PushDeliveryHarness();
        var refused = Error.Unexpected("InternalCommand.Write", "row could not be written", "test");
        harness.Scheduler
            .Setup(x => x.ScheduleAsync(It.IsAny<IInternalCommand>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<Guid>(refused));

        Result<PushNotificationDTO> result = await harness.CreateSendHandler().HandleAsync(CreateCommand());

        result.IsFailure.Should().BeTrue("a committed audit row with no delivery queued would answer every retry of its dedup key");
        result.Errors.Should().ContainSingle().Which.Code.Should().Be("InternalCommand.Write");
    }

    [Fact]
    public async Task HandleAsync_WhenNoRecipients_ReturnsValidationFailure_WithoutWritingOrScheduling()
    {
        var harness = new PushDeliveryHarness(recipientCount: 0);

        Result<PushNotificationDTO> result = await harness.CreateSendHandler().HandleAsync(CreateCommand());

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().Contain(e => e.Code == "PushNotification.NoRecipients");
        harness.Notifications.Should().BeEmpty();
        harness.Scheduled.Should().BeEmpty();
    }

    [Fact]
    public async Task HandleAsync_WhenCreateFails_ReturnsFailure()
    {
        var harness = new PushDeliveryHarness();

        // Empty title violates PushNotification invariants
        var command = new SendPushNotificationCommand(
            new SendPushNotificationRequest(string.Empty, "Test Body"),
            SentByUserId: 1);

        Result<PushNotificationDTO> result = await harness.CreateSendHandler().HandleAsync(command);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().Contain(e => e.Code == "PushNotification.Title.Empty");
        harness.Scheduled.Should().BeEmpty();
    }

    // -- Deduplication (gap 12) --
    [Fact]
    public async Task HandleAsync_WithDedupKeyAlreadySent_ReturnsExistingDTOWithoutAddScheduleOrSend()
    {
        var harness = new PushDeliveryHarness();
        await harness.SendAndDeliverAsync(CreateCommand() with { DedupKey = "key-1" });
        harness.Scheduled.Clear();
        harness.LiveSends.Clear();
        harness.UnitOfWork.Invocations.Clear();

        Result<PushNotificationDTO> result = await harness.CreateSendHandler().HandleAsync(CreateCommand() with { DedupKey = "key-1" });

        result.IsSuccess.Should().BeTrue();
        result.Value!.Status.Should().Be(nameof(PushNotificationStatus.Sent), "the existing notification is returned as it stands");
        harness.Notifications.Should().ContainSingle();
        harness.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
        harness.Scheduled.Should().BeEmpty();
        harness.LiveSends.Should().BeEmpty();
    }

    // M106: the stored key is scoped to the sender, so another sender's notification under the same
    // raw client key neither suppresses this send nor is returned to this caller.
    [Fact]
    public async Task HandleAsync_WithAClientKeyAnotherSenderAlreadyUsed_StillSends()
    {
        var harness = new PushDeliveryHarness();
        harness.Notifications.Add(PushNotification.Create("Other Title", "Other Body", sentByUserId: 7, recipientCount: 5, dedupKey: "weekly-40").Value!);

        Result<PushNotificationDTO> result = await harness.SendAndDeliverAsync(
            new SendPushNotificationCommand(new SendPushNotificationRequest("Mine", "Body"), SentByUserId: 2)
            {
                DedupKey = "weekly-40",
            });

        result.IsSuccess.Should().BeTrue();
        result.Value!.Title.Should().Be("Mine");
        harness.LiveSender.Verify(
            x => x.SendToUsersAsync(
                It.IsAny<IEnumerable<UserIdentifierType>>(),
                "Mine",
                "Body",
                null,
                It.IsAny<CancellationToken>()),
            Times.Once);
        harness.Notifications.Should().HaveCount(2);
        harness.Notifications[^1].DedupKey.Should().NotBe("weekly-40");
    }

    [Fact]
    public async Task HandleAsync_TheSameClientKey_MapsToOneStoredKeyPerSender()
    {
        var harness = new PushDeliveryHarness();
        var sut = harness.CreateSendHandler();

        // Sender 1 sends, then retries with the same key (a dedup hit), then sender 2 reuses the key.
        await sut.HandleAsync(CreateCommand() with { DedupKey = "weekly-40" });
        await sut.HandleAsync(CreateCommand() with { DedupKey = "weekly-40" });
        var otherSender = new SendPushNotificationCommand(
            new SendPushNotificationRequest("Test Title", "Test Body"),
            SentByUserId: 2)
        {
            DedupKey = "weekly-40",
        };
        await sut.HandleAsync(otherSender);

        harness.Notifications.Should().HaveCount(2, "the retry deduplicates and the second sender does not");
        harness.Notifications[0].DedupKey.Should().NotBeNull().And.HaveLength(64).And.NotBe("weekly-40");
        harness.Notifications[1].DedupKey.Should().NotBe(harness.Notifications[0].DedupKey, "a second sender gets its own key");
        harness.Scheduled.Should().HaveCount(2, "only the two real sends queue a delivery");
    }

    [Fact]
    public async Task HandleAsync_WithUnseenDedupKey_SendsNormally()
    {
        var harness = new PushDeliveryHarness();

        Result<PushNotificationDTO> result = await harness.SendAndDeliverAsync(CreateCommand() with { DedupKey = "key-unseen" });

        result.IsSuccess.Should().BeTrue();
        result.Value!.Status.Should().Be(nameof(PushNotificationStatus.Sent));
        harness.Notifications.Should().ContainSingle();
    }

    [Fact]
    public async Task HandleAsync_WithNullDedupKey_NeverQueriesForDuplicates()
    {
        var harness = new PushDeliveryHarness();

        SendPushNotificationCommand command = CreateCommand();
        command.DedupKey.Should().BeNull();
        Result<PushNotificationDTO> result = await harness.SendAndDeliverAsync(command);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Status.Should().Be(nameof(PushNotificationStatus.Sent));
        harness.ReadRepo.Verify(AnyDedupLookup(), Times.Never);
        harness.LiveSends.Should().ContainSingle();
    }

    // M180: the lost unique-index race propagates (409 via DbUpdateExceptionHandler) instead of
    // returning the winner while the failed insert stays tracked and breaks the transactional commit.
    [Fact]
    public async Task HandleAsync_WhenSaveHitsDedupUniqueIndex_PropagatesTheSaveFailure_WithoutScheduling()
    {
        var harness = new PushDeliveryHarness();
        harness.UnitOfWork.Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Violation of UNIQUE KEY constraint on DedupKey"));

        Func<Task> act = () => harness.CreateSendHandler().HandleAsync(CreateCommand() with { DedupKey = "key-2" });

        await act.Should().ThrowAsync<InvalidOperationException>();
        harness.Scheduled.Should().BeEmpty();
        harness.ReadRepo.Verify(AnyDedupLookup(), Times.Once);
    }

    // -- Scope key --
    [Fact]
    public async Task HandleAsync_WithScopedRequest_PersistsScopeKeyAndReturnsItOnTheDTO()
    {
        var harness = new PushDeliveryHarness();

        Result<PushNotificationDTO> result = await harness.CreateSendHandler().HandleAsync(CreateCommand(scopeKey: "event:2"));

        result.IsSuccess.Should().BeTrue();
        result.Value!.ScopeKey.Should().Be("event:2");
        harness.Notifications.Should().ContainSingle().Which.ScopeKey.Should().Be("event:2");
    }

    [Fact]
    public async Task HandleAsync_WithUnscopedRequest_LeavesScopeKeyNull()
    {
        var harness = new PushDeliveryHarness();

        Result<PushNotificationDTO> result = await harness.CreateSendHandler().HandleAsync(CreateCommand());

        result.IsSuccess.Should().BeTrue();
        result.Value!.ScopeKey.Should().BeNull();
        harness.Notifications.Should().ContainSingle().Which.ScopeKey.Should().BeNull();
    }

    [Fact]
    public async Task HandleAsync_WithScopeKeyExceedingMaxLength_ReturnsFailure()
    {
        var harness = new PushDeliveryHarness();

        Result<PushNotificationDTO> result = await harness.CreateSendHandler()
            .HandleAsync(CreateCommand(scopeKey: new string('x', PushNotification.ScopeKeyMaxLength + 1)));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().Contain(e => e.Code == "PushNotification.ScopeKey.TooLong");
    }

    // -- Atomicity (M86) --

    // The audit row (carrying DedupKey) and the first page's queue row are one unit: without a
    // transaction a fault between them leaves a committed row nothing delivers, and every retry of
    // the same key short-circuits on it.
    [Fact]
    public void SendPushNotificationCommand_IsTransactional_SoTheAuditRowAndTheQueueRowCommitTogether() =>
        typeof(SendPushNotificationCommand).Should().Implement<ITransactional>(
            "the audit row must roll back with the delivery schedule, or a retry with the same DedupKey "
            + "short-circuits on an undelivered notification forever");

    [Fact]
    public async Task HandleAsync_SmallSend_EndToEnd_WritesOneInboxRowPerRecipient()
    {
        var harness = new PushDeliveryHarness();

        await harness.SendAndDeliverAsync(CreateCommand());

        harness.Inbox.Select(u => u.UserId).Should().Equal(100, 101, 102);
        harness.Inbox.Should().OnlyContain(u => !u.IsRead && u.PushNotificationId == harness.Notifications[0].Id);
    }
}
