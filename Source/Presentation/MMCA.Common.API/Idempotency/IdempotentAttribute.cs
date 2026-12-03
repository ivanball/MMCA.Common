using Microsoft.AspNetCore.Mvc;

namespace MMCA.Common.API.Idempotency;

/// <summary>
/// Marks a controller action as idempotent. When applied, the <see cref="IdempotencyFilter"/> action filter
/// deduplicates requests based on the <c>Idempotency-Key</c> request header. If the header is absent,
/// the action executes normally without deduplication.
/// </summary>
/// <remarks>
/// Uses <see cref="ServiceFilterAttribute"/> so that <see cref="IdempotencyFilter"/> is resolved from DI;
/// the filter reads <see cref="Application.Interfaces.ICacheService"/> from the request's services.
/// The filter must be registered in DI (see <see cref="DependencyInjection"/>).
/// <para>
/// Exclusivity is bounded: a duplicate is held off by a 30-second distributed lock lease that is not
/// renewed (ADR-017). An action that runs longer than that is no longer exclusive for the rest of its
/// run, so a duplicate arriving after the lease lapses executes too. Keep an idempotent action short,
/// or make the operation naturally idempotent.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
public sealed class IdempotentAttribute() : ServiceFilterAttribute(typeof(IdempotencyFilter));
