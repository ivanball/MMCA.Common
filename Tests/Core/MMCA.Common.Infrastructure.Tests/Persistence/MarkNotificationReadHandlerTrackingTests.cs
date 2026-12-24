using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Notifications.UserNotifications.UseCases.MarkRead;
using MMCA.Common.Domain.Notifications.UserNotifications;
using MMCA.Common.Infrastructure.Persistence.Repositories;
using Moq;
using NotificationTestDbContext = MMCA.Common.Infrastructure.Tests.Persistence.MarkAllNotificationsReadHandlerTrackingTests.NotificationTestDbContext;

namespace MMCA.Common.Infrastructure.Tests.Persistence;

/// <summary>
/// Runs the real <see cref="MarkNotificationReadHandler"/> against SQLite. The handler loads one row,
/// changes it and saves, so an untracked load would answer success and store nothing: only a fresh read
/// of the database can show that.
/// </summary>
public sealed class MarkNotificationReadHandlerTrackingTests : IDisposable
{
    private const UserIdentifierType Owner = 7;

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly NotificationTestDbContext _context;
    private readonly MarkNotificationReadHandler _sut;

    public MarkNotificationReadHandlerTrackingTests()
    {
        _connection.Open();
        _context = CreateContext();
        _context.Database.EnsureCreated();

        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(x => x.GetRepository<UserNotification, UserNotificationIdentifierType>())
            .Returns(new EFRepository<UserNotification, UserNotificationIdentifierType>(_context, timeProvider: TimeProvider.System));
        unitOfWork.Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken token) => _context.SaveChangesAsync(token));

        _sut = new MarkNotificationReadHandler(unitOfWork.Object, TimeProvider.System);
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Theory]
    [InlineData(Owner, true)]
    [InlineData(8, false)]
    public async Task OnlyTheOwnersRequest_MarksTheRowInTheDatabase(UserIdentifierType caller, bool marked)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var notification = UserNotification.Create(Owner, pushNotificationId: 100).Value!;
        _context.UserNotifications.Add(notification);
        await _context.SaveChangesAsync(cancellationToken);
        _context.ChangeTracker.Clear();

        var result = await _sut.HandleAsync(new MarkNotificationReadCommand(notification.Id, caller), cancellationToken);

        result.IsSuccess.Should().Be(marked);
        await using var verification = CreateContext();
        var stored = await verification.UserNotifications.AsNoTracking().SingleAsync(cancellationToken);
        stored.IsRead.Should().Be(marked);
        stored.ReadOn.HasValue.Should().Be(marked);
    }

    private NotificationTestDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<NotificationTestDbContext>().UseSqlite(_connection).Options);
}
