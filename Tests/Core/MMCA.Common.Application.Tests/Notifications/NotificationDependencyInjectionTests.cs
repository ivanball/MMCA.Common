using AwesomeAssertions;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.Notifications;
using MMCA.Common.Application.Notifications.PushNotifications.DTOs;
using MMCA.Common.Application.Notifications.PushNotifications.UseCases.GetHistory;
using MMCA.Common.Application.Notifications.PushNotifications.UseCases.Send;
using MMCA.Common.Application.Notifications.UserNotifications.UseCases.GetInbox;
using MMCA.Common.Application.Notifications.UserNotifications.UseCases.GetUnreadCount;
using MMCA.Common.Application.Notifications.UserNotifications.UseCases.MarkAllRead;
using MMCA.Common.Application.Notifications.UserNotifications.UseCases.MarkRead;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Decorators;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Notifications.PushNotifications;
using MMCA.Common.Shared.Notifications.UserNotifications;
using Moq;

namespace MMCA.Common.Application.Tests.Notifications;

public sealed class NotificationDependencyInjectionTests
{
    [Theory]
    [InlineData(typeof(ICommandHandler<SendPushNotificationCommand, Result<PushNotificationDTO>>), typeof(SendPushNotificationHandler))]
    [InlineData(typeof(ICommandHandler<MarkNotificationReadCommand, Result>), typeof(MarkNotificationReadHandler))]
    [InlineData(typeof(ICommandHandler<MarkAllNotificationsReadCommand, Result>), typeof(MarkAllNotificationsReadHandler))]
    [InlineData(typeof(IQueryHandler<GetNotificationHistoryQuery, Result<PagedCollectionResult<PushNotificationDTO>>>), typeof(GetNotificationHistoryHandler))]
    [InlineData(typeof(IQueryHandler<GetMyNotificationsQuery, Result<PagedCollectionResult<UserNotificationDTO>>>), typeof(GetMyNotificationsHandler))]
    [InlineData(typeof(IQueryHandler<GetUnreadNotificationCountQuery, Result<int>>), typeof(GetUnreadNotificationCountHandler))]
    public void AddNotificationApplicationServices_RegistersTheHandler(Type serviceType, Type expectedImplementation)
    {
        var services = new ServiceCollection();
        services.AddNotificationApplicationServices();

        ServiceDescriptor? descriptor = services.FirstOrDefault(d => d.ServiceType == serviceType);

        descriptor.Should().NotBeNull();
        descriptor!.ImplementationType.Should().Be(expectedImplementation);
    }

    // NTF-2: the dead-letter callback that keeps a notification from staying pending forever.
    [Fact]
    public void AddNotificationApplicationServices_RegistersTheDeliveryPageDeadLetterHandler()
    {
        var services = new ServiceCollection();
        services.AddNotificationApplicationServices();

        services.Should().ContainSingle(d =>
            d.ServiceType == typeof(IInternalCommandDeadLetterHandler<DeliverPushNotificationPageInternalCommand>)
            && d.ImplementationType == typeof(DeliverPushNotificationPageDeadLetterHandler));
    }

    // The request validator was registered and never ran: the pipeline asks for a validator of the
    // command. A malformed scope key was then accepted, and no scoped reader ever saw the message.
    [Fact]
    public async Task ASendWithAMalformedScopeKey_IsRefusedByTheValidatorsThePipelineResolves()
    {
        var services = new ServiceCollection();
        services.AddNotificationApplicationServices();
        await using var provider = services.BuildServiceProvider();
        var handler = new Mock<ICommandHandler<SendPushNotificationCommand, Result<PushNotificationDTO>>>();
        var sut = new ValidatingCommandDecorator<SendPushNotificationCommand, Result<PushNotificationDTO>>(
            handler.Object,
            provider.GetServices<IValidator<SendPushNotificationCommand>>(),
            NullLogger<ValidatingCommandDecorator<SendPushNotificationCommand, Result<PushNotificationDTO>>>.Instance);

        var result = await sut.HandleAsync(
            new SendPushNotificationCommand(new SendPushNotificationRequest("Title", "Body") { ScopeKey = "room:1" }, SentByUserId: 1),
            TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be("SendPushNotification.ScopeKey.Invalid");
        handler.VerifyNoOtherCalls();
    }

    [Fact]
    public void AddNotificationApplicationServices_RegistersDTOMapper()
    {
        var services = new ServiceCollection();
        services.AddNotificationApplicationServices();

        ServiceDescriptor? descriptor = services.FirstOrDefault(
            d => d.ServiceType == typeof(PushNotificationDTOMapper));

        descriptor.Should().NotBeNull();
    }

    // N6: no Null default that fails every send; the host must register its own provider.
    [Fact]
    public void AddNotificationApplicationServices_RegistersNoDefaultRecipientProvider()
    {
        var services = new ServiceCollection();
        services.AddNotificationApplicationServices();

        services.Should().NotContain(d => d.ServiceType == typeof(INotificationRecipientProvider));
    }

    [Fact]
    public void Startup_WithoutARecipientProvider_FailsNamingTheRegistration()
    {
        var services = new ServiceCollection();
        services.AddNotificationApplicationServices();
        using var provider = services.BuildServiceProvider();

        Action act = () => _ = provider.GetRequiredService<IOptions<NotificationSettings>>().Value;

        act.Should().Throw<OptionsValidationException>()
            .WithMessage("*AddNotificationApplicationServices()*INotificationRecipientProvider*");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Startup_WithARecipientProvider_RegisteredBeforeOrAfter_Validates(bool registerFirst)
    {
        var services = new ServiceCollection();
        if (registerFirst)
        {
            services.AddScoped<INotificationRecipientProvider, StubRecipientProvider>();
        }

        services.AddNotificationApplicationServices();
        if (!registerFirst)
        {
            services.AddScoped<INotificationRecipientProvider, StubRecipientProvider>();
        }

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptions<NotificationSettings>>().Value.DeliveryPageSize.Should().Be(500);
    }

    [Fact]
    public void AddNotificationApplicationServices_RegistersThePagedDeliveryHandler()
    {
        var services = new ServiceCollection();
        services.AddNotificationApplicationServices();

        services.Should().Contain(d =>
            d.ServiceType == typeof(ICommandHandler<DeliverPushNotificationPageInternalCommand, Result>)
            && d.ImplementationType == typeof(DeliverPushNotificationPageInternalCommandHandler));
    }

    [Fact]
    public void AddNotificationApplicationServices_AfterThePipelineIsClosed_ThrowsNamingTheCall()
    {
        var services = new ServiceCollection();
        services.AddApplication();
        services.AddApplicationDecorators();

        Action act = () => services.AddNotificationApplicationServices();

        act.Should().Throw<InvalidOperationException>().WithMessage("*'AddNotificationApplicationServices'*AddApplicationDecorators()*");
    }

    private sealed class StubRecipientProvider : INotificationRecipientProvider
    {
        public Task<IReadOnlyList<UserIdentifierType>> GetRecipientPageAsync(
            UserIdentifierType? afterUserId,
            int take,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<UserIdentifierType>>(afterUserId is null ? [1] : []);

        public Task<int> CountRecipientsAsync(CancellationToken cancellationToken = default) => Task.FromResult(1);
    }

    [Fact]
    public void AddNotificationApplicationServices_ReturnsServiceCollection_ForChaining()
    {
        var services = new ServiceCollection();

        IServiceCollection result = services.AddNotificationApplicationServices();

        result.Should().BeSameAs(services);
    }
}
