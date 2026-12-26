using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Markers;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Architecture.Tests.RequestAuthorizationFixtures;

/// <summary>Compliant: gated by a permission.</summary>
internal sealed record GatedFixtureCommand : ICommand<Result>, IRequiresPermission
{
    public string Permission => "fixture:request-authorization";
}

/// <summary>Compliant: deliberately open, with a reason.</summary>
[AuthorizationNotRequired("fixture: a public lookup")]
internal sealed record OpenFixtureQuery : IQuery<Result>;

/// <summary>A base that declares its derived requests open.</summary>
[AuthorizationNotRequired("fixture: every derived request is open")]
internal abstract record OpenFixtureCommandBase : ICommand<Result>;

/// <summary>Compliant: inherits the open declaration.</summary>
internal sealed record InheritsOpenFixtureCommand : OpenFixtureCommandBase;

/// <summary>Violation: declares nothing, so it runs for any caller.</summary>
internal sealed record UndeclaredFixtureCommand : ICommand<Result>;

/// <summary>Violation: gated and marked open at once.</summary>
[AuthorizationNotRequired("fixture: contradicts the marker")]
internal sealed record BothFixtureQuery : IQuery<Result>, IRequiresPermission
{
    public string Permission => "fixture:request-authorization";
}

/// <summary>Violation: marked open with no reason.</summary>
[AuthorizationNotRequired(" ")]
internal sealed record BlankReasonFixtureCommand : ICommand<Result>;

/// <summary>Violation: carries no result-type marker and declares nothing; only its handler names it.</summary>
internal sealed record UnmarkedFixtureCommand;

/// <summary>Violation: named only by an abstract handler base, which is all a package may ship.</summary>
internal sealed record BaseHandledFixtureQuery;

/// <summary>The base through which the scan must find <see cref="BaseHandledFixtureQuery"/>.</summary>
/// <typeparam name="TUser">Open on purpose, like the framework's own handler bases.</typeparam>
internal abstract class BaseHandledFixtureQueryHandlerBase<TUser> : IQueryHandler<BaseHandledFixtureQuery, Result>
{
    public TUser? User { get; init; }

    public Task<Result> HandleAsync(BaseHandledFixtureQuery query, CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Success());
}

/// <summary>The handler through which the scan must find <see cref="UnmarkedFixtureCommand"/>.</summary>
internal sealed class UnmarkedFixtureCommandHandler : ICommandHandler<UnmarkedFixtureCommand, Result>
{
    public Task<Result> HandleAsync(UnmarkedFixtureCommand command, CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Success());
}
