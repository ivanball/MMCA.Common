using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.Notifications.PushNotifications.DTOs;
using MMCA.Common.Application.Notifications.PushNotifications.UseCases.GetHistory;
using MMCA.Common.Application.Notifications.PushNotifications.UseCases.Send;
using MMCA.Common.Application.Notifications.UserNotifications.UseCases.GetInbox;
using MMCA.Common.Application.Notifications.UserNotifications.UseCases.GetUnreadCount;
using MMCA.Common.Application.Notifications.UserNotifications.UseCases.MarkAllRead;
using MMCA.Common.Application.Notifications.UserNotifications.UseCases.MarkRead;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Domain.Notifications.PushNotifications;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Notifications.PushNotifications;
using MMCA.Common.Shared.Notifications.UserNotifications;

namespace MMCA.Common.Application.Notifications;

/// <summary>
/// Registers Notification feature module application-layer services into the DI container.
/// The handlers, mapper, projector and query service use <c>TryAddScoped</c> so consuming apps can
/// override individual handlers.
/// </summary>
public static class DependencyInjection
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers all notification application services: command/query handlers (the paged
        /// delivery internal command included), DTO mapper and projector, every validator in this
        /// assembly (internal types included, the send-request validator among them), entity query
        /// service, the delivery dead-letter callback and the start-time recipient-provider check.
        /// </summary>
        /// <remarks>
        /// The host must register its own <see cref="INotificationRecipientProvider"/> (for example
        /// <c>services.AddScoped&lt;INotificationRecipientProvider, MyRecipientProvider&gt;()</c>), before
        /// or after this call. There is no default: a host that registers none fails at startup with a
        /// message naming the registration, instead of failing every send.
        /// </remarks>
        /// <returns>The <see cref="IServiceCollection"/> for chaining.</returns>
        /// <exception cref="InvalidOperationException">
        /// The decorator pipeline is already closed, so the handlers registered here would run
        /// undecorated. Call it before <c>AddApplicationDecorators()</c>, or inside
        /// <c>AddMmcaApplicationPipeline(...)</c>.
        /// </exception>
        public IServiceCollection AddNotificationApplicationServices()
        {
            Application.DependencyInjection.ThrowIfPipelineSealed(services, nameof(AddNotificationApplicationServices));

            // PushNotification aggregate services. Its navigation populator is the open-generic
            // NullNavigationPopulator<> every host registers through AddApplication.
            services.TryAddScoped<IEntityQueryService<PushNotification, PushNotificationDTO, PushNotificationIdentifierType>,
                EntityQueryService<PushNotification, PushNotificationDTO, PushNotificationIdentifierType>>();

            // DTO mapper
            services.TryAddScoped<PushNotificationDTOMapper>();
            services.TryAddScoped<IEntityDTOMapper<PushNotification, PushNotificationDTO, PushNotificationIdentifierType>,
                PushNotificationDTOMapper>();

            // DTO projector: registering it is what makes a PushNotification list read through
            // IEntityQueryService.GetAllAsync use projection pushdown (the query service resolves it
            // through its longer constructor); the shipped history read (GetNotificationHistoryHandler)
            // maps materialized rows and does not use it. The projected values are pinned equal to
            // the mapper's by test.
            services.TryAddScoped<PushNotificationDTOProjector>();
            services.TryAddScoped<IEntityDTOProjector<PushNotification, PushNotificationDTO, PushNotificationIdentifierType>,
                PushNotificationDTOProjector>();

            // Command handlers
            services.TryAddScoped<ICommandHandler<SendPushNotificationCommand, Result<PushNotificationDTO>>,
                SendPushNotificationHandler>();
            services.TryAddScoped<ICommandHandler<MarkNotificationReadCommand, Result>,
                MarkNotificationReadHandler>();
            services.TryAddScoped<ICommandHandler<MarkAllNotificationsReadCommand, Result>,
                MarkAllNotificationsReadHandler>();

            // Query handlers
            services.TryAddScoped<IQueryHandler<GetNotificationHistoryQuery, Result<PagedCollectionResult<PushNotificationDTO>>>,
                GetNotificationHistoryHandler>();
            services.TryAddScoped<IQueryHandler<GetMyNotificationsQuery, Result<PagedCollectionResult<UserNotificationDTO>>>,
                GetMyNotificationsHandler>();
            services.TryAddScoped<IQueryHandler<GetUnreadNotificationCountQuery, Result<int>>,
                GetUnreadNotificationCountHandler>();

            // Every validator in this assembly (internal types included)
            services.AddValidatorsFromAssemblyContaining<SendPushNotificationRequestValidator>(includeInternalTypes: true);

            // The pipeline looks for a validator of the COMMAND. A module scan adds this link for its own
            // commands; this assembly is not scanned, so without it the request validator never runs.
            services.AddCommandRequestValidator<SendPushNotificationCommand, SendPushNotificationRequest>();

            // The paged delivery behind every send (ADR-114): registered here, with the other handlers,
            // so the decorators wrap it and the internal-command processor finds it.
            services.TryAddScoped<ICommandHandler<DeliverPushNotificationPageInternalCommand, Result>,
                DeliverPushNotificationPageInternalCommandHandler>();

            // A dead-lettered page ends the walk; this marks the notification failed instead of
            // leaving it pending forever (run by the internal-command processor after the stamp).
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IInternalCommandDeadLetterHandler<DeliverPushNotificationPageInternalCommand>,
                DeliverPushNotificationPageDeadLetterHandler>());

            // No default recipient provider: the host registers its own (before or after this call),
            // and startup fails, naming the registration, when none is registered.
            services.AddOptions<NotificationSettings>().ValidateOnStart();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<NotificationSettings>, NotificationRecipientProviderValidator>());

            return services;
        }
    }
}
