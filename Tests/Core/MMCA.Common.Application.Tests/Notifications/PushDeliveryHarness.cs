using System.Linq.Expressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.Notifications;
using MMCA.Common.Application.Notifications.PushNotifications.DTOs;
using MMCA.Common.Application.Notifications.PushNotifications.UseCases.Send;
using MMCA.Common.Domain.Notifications.PushNotifications;
using MMCA.Common.Domain.Notifications.UserNotifications;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Notifications.PushNotifications;
using Moq;

namespace MMCA.Common.Application.Tests.Notifications;

/// <summary>
/// One in-memory world for the send handler and the delivery page handler: the notification and inbox
/// repositories evaluate the handlers' predicates against lists, the scheduler records each scheduled
/// page, and <see cref="SendAndDeliverAsync"/> drains those pages the way the processor would.
/// </summary>
internal sealed class PushDeliveryHarness
{
    public PushDeliveryHarness(int recipientCount = 3)
    {
        Recipients = [.. Enumerable.Range(100, recipientCount)];

        UnitOfWork.Setup(x => x.GetRepository<PushNotification, PushNotificationIdentifierType>()).Returns(NotificationRepo.Object);
        UnitOfWork.Setup(x => x.GetReadRepository<PushNotification, PushNotificationIdentifierType>()).Returns(ReadRepo.Object);
        UnitOfWork.Setup(x => x.GetRepository<UserNotification, UserNotificationIdentifierType>()).Returns(InboxRepo.Object);
        UnitOfWork.Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        ReadRepo.Setup(AnyDedupLookup())
            .Returns((
                IEnumerable<string> _,
                Expression<Func<PushNotification, bool>>? where,
                Expression<Func<PushNotification, string>>? _,
                Expression<Func<PushNotification, PushNotification>>? _,
                bool _,
                bool _,
                CancellationToken _) =>
            {
                Func<PushNotification, bool> predicate = where?.Compile() ?? (_ => true);
                IReadOnlyCollection<PushNotification> matches = [.. Notifications.Where(predicate)];
                return Task.FromResult(matches);
            });
        NotificationRepo.Setup(x => x.AddAsync(It.IsAny<PushNotification>(), It.IsAny<CancellationToken>()))
            .Callback<PushNotification, CancellationToken>((notification, _) => Notifications.Add(notification))
            .Returns(Task.CompletedTask);

        // Every notification carries id 0 in memory (the database assigns ids), so the lookup answers
        // with the latest one added.
        NotificationRepo.Setup(x => x.GetByIdAsync(
                It.IsAny<PushNotificationIdentifierType>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Notifications.LastOrDefault());

        InboxRepo.Setup(x => x.ExistsAsync(
                It.IsAny<Expression<Func<UserNotification, bool>>>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Expression<Func<UserNotification, bool>> where, bool _, CancellationToken _) =>
                Inbox.Any(where.Compile()));
        InboxRepo.Setup(x => x.AddRangeAsync(It.IsAny<IEnumerable<UserNotification>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<UserNotification>, CancellationToken>((rows, _) => Inbox.AddRange(rows))
            .Returns(Task.CompletedTask);

        // The provider honors the page contract over the in-memory audience: distinct, ascending,
        // after the cursor, at most one page.
        RecipientProvider.Setup(x => x.GetRecipientPageAsync(It.IsAny<UserIdentifierType?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((UserIdentifierType? after, int take, CancellationToken _) =>
            {
                RecipientPageReads.Add((after, take));
                return [.. Recipients.Where(id => after is null || id > after).Distinct().Order().Take(take)];
            });
        RecipientProvider.Setup(x => x.CountRecipientsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Recipients.Distinct().Count());

        LiveSender.Setup(x => x.SendToUsersAsync(
                It.IsAny<IEnumerable<UserIdentifierType>>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Dictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<UserIdentifierType>, string, string, Dictionary<string, string>?, CancellationToken>(
                (ids, _, _, metadata, _) =>
                {
                    LiveSends.Add([.. ids]);
                    LiveMetadata = metadata;
                })
            .Returns(Task.CompletedTask);

        NativeSender.Setup(x => x.SendToUsersAsync(
                It.IsAny<IEnumerable<UserIdentifierType>>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Dictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => NativeOutcome);

        Scheduler.Setup(x => x.ScheduleAsync(It.IsAny<IInternalCommand>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .Callback<IInternalCommand, DateTimeOffset?, CancellationToken>((command, _, _) =>
                Scheduled.Add((DeliverPushNotificationPageInternalCommand)command))
            .ReturnsAsync(() => Result.Success(Guid.NewGuid()));
    }

    public Mock<IUnitOfWork> UnitOfWork { get; } = new();

    public Mock<IRepository<PushNotification, PushNotificationIdentifierType>> NotificationRepo { get; } = new();

    public Mock<IReadRepository<PushNotification, PushNotificationIdentifierType>> ReadRepo { get; } = new();

    public Mock<IRepository<UserNotification, UserNotificationIdentifierType>> InboxRepo { get; } = new();

    public Mock<INotificationRecipientProvider> RecipientProvider { get; } = new();

    public Mock<IPushNotificationSender> LiveSender { get; } = new();

    public Mock<INativePushSender> NativeSender { get; } = new();

    public Mock<IInternalCommandScheduler> Scheduler { get; } = new();

    public IReadOnlyList<UserIdentifierType> Recipients { get; set; }

    /// <summary>Every page read of the provider: the cursor and the page size asked for.</summary>
    public List<(UserIdentifierType? After, int Take)> RecipientPageReads { get; } = [];

    public NativePushOutcome NativeOutcome { get; set; } = NativePushOutcome.None;

    public int PageSize { get; set; } = 500;

    public List<PushNotification> Notifications { get; } = [];

    public List<UserNotification> Inbox { get; } = [];

    public List<DeliverPushNotificationPageInternalCommand> Scheduled { get; } = [];

    public List<List<UserIdentifierType>> LiveSends { get; } = [];

    public Dictionary<string, string>? LiveMetadata { get; private set; }

    public List<LogEntry> Log { get; } = [];

    public PushNotificationDTOMapper Mapper { get; } = new();

    public SendPushNotificationHandler CreateSendHandler() =>
        new(UnitOfWork.Object, RecipientProvider.Object, Scheduler.Object, Mapper, new CapturingLogger<SendPushNotificationHandler>(Log));

    public DeliverPushNotificationPageDeadLetterHandler CreateDeadLetterHandler() =>
        new(UnitOfWork.Object, new CapturingLogger<DeliverPushNotificationPageDeadLetterHandler>(Log));

    public DeliverPushNotificationPageInternalCommandHandler CreatePageHandler() =>
        new(
            UnitOfWork.Object,
            RecipientProvider.Object,
            LiveSender.Object,
            NativeSender.Object,
            Scheduler.Object,
            Options.Create(new NotificationSettings { DeliveryPageSize = PageSize }),
            new CapturingLogger<DeliverPushNotificationPageInternalCommandHandler>(Log));

    /// <summary>
    /// Sends, then runs every scheduled page in order until none is left, as the processor would.
    /// Returns the send's own result, or on success the notification's state after the last page.
    /// </summary>
    public async Task<Result<PushNotificationDTO>> SendAndDeliverAsync(SendPushNotificationCommand command)
    {
        Result<PushNotificationDTO> sent = await CreateSendHandler().HandleAsync(command);
        if (sent.IsFailure)
        {
            return sent;
        }

        var pageHandler = CreatePageHandler();
        for (var next = 0; next < Scheduled.Count; next++)
        {
            Result page = await pageHandler.HandleAsync(Scheduled[next]);
            if (page.IsFailure)
            {
                return Result.Failure<PushNotificationDTO>(page.Errors);
            }
        }

        return Notifications.Count == 0 ? sent : Result.Success(Mapper.MapToDTO(Notifications[^1]));
    }

    public static Expression<Func<
        IReadRepository<PushNotification, PushNotificationIdentifierType>,
        Task<IReadOnlyCollection<PushNotification>>>> AnyDedupLookup() =>
        r => r.GetAllAsync(
            It.IsAny<IEnumerable<string>>(),
            It.IsAny<Expression<Func<PushNotification, bool>>>(),
            It.IsAny<Expression<Func<PushNotification, string>>>(),
            It.IsAny<Expression<Func<PushNotification, PushNotification>>>(),
            It.IsAny<bool>(),
            It.IsAny<bool>(),
            It.IsAny<CancellationToken>());

    public static SendPushNotificationCommand CreateCommand(string? scopeKey = null) =>
        new(new SendPushNotificationRequest("Test Title", "Test Body") { ScopeKey = scopeKey }, SentByUserId: 1);

    public sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    private sealed class CapturingLogger<T>(List<LogEntry> sink) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            sink.Add(new LogEntry(logLevel, formatter(state, exception), exception));
    }
}
