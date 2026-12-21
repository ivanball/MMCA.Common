using System.Linq.Expressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging;
using MMCA.Common.API.Controllers;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.UseCases.Crud.Scoping;
using MMCA.Common.Architecture.Tests.ControllerConventionFixtures;
using MMCA.Common.Domain.Specifications;

namespace MMCA.Common.Architecture.Tests.Api.ReadScope;

// Cases (f) to (j) of the caller-read requirement: where a caller read may sit (an expression tree, an
// async state machine, a scope provider), and the base-hook-only overrides that read nothing.
public sealed partial class EntityReadScopeCallerReadTests
{
    /// <summary>Orders the rows newest first over another specification's criteria (or none).</summary>
    public sealed class NewestFirstOverFixtureSpecification : QuerySpecification<ControllerConventionFixtureEntity, int>
    {
        public NewestFirstOverFixtureSpecification(Specification<ControllerConventionFixtureEntity, int>? inner)
        {
            Criteria = inner?.Criteria ?? (_ => true);
            AddOrderBy(entity => entity.Id, descending: true);
        }

        public override Expression<Func<ControllerConventionFixtureEntity, bool>> Criteria { get; }
    }

    /// <summary>Case (f), compliant: the only caller read is a member reference inside the expression tree handed to a specification.</summary>
    [Authorize]
    public sealed class ExpressionTreeReadScopeFixtureController(
        IEntityQueryService<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int> queryService,
        ILogger<EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>> logger,
        ICurrentUserService currentUser)
        : EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>(queryService, logger)
    {
        protected override ValueTask<Specification<ControllerConventionFixtureEntity, int>?> GetReadSpecificationAsync(
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<Specification<ControllerConventionFixtureEntity, int>?>(
                new InlineSpecification<ControllerConventionFixtureEntity, int>(entity => entity.CreatedBy == currentUser.UserId));
    }

    /// <summary>Case (g), compliant: an async override that reads the current user after an await.</summary>
    [Authorize]
    public sealed class AsyncCurrentUserReadScopeFixtureController(
        IEntityQueryService<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int> queryService,
        ILogger<EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>> logger,
        ICurrentUserService currentUser)
        : EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>(queryService, logger)
    {
        protected override async ValueTask<Specification<ControllerConventionFixtureEntity, int>?> GetReadSpecificationAsync(
            CancellationToken cancellationToken)
        {
            await Task.Yield();
            var userId = currentUser.UserId;
            return userId is { } owner
                ? new OwnedByUserSpecification<ControllerConventionFixtureEntity, int>(owner)
                : new InlineSpecification<ControllerConventionFixtureEntity, int>(_ => false);
        }
    }

    /// <summary>Case (h), compliant: the override reads the caller only through an injected scope provider.</summary>
    [Authorize]
    public sealed class ScopeProviderReadScopeFixtureController(
        IEntityQueryService<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int> queryService,
        ILogger<EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>> logger,
        IEntityScopeProvider<ControllerConventionFixtureEntity, int> scopeProvider)
        : EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>(queryService, logger)
    {
        protected override ValueTask<Specification<ControllerConventionFixtureEntity, int>?> GetReadSpecificationAsync(
            CancellationToken cancellationToken) =>
            scopeProvider.GetScopeAsync(cancellationToken);
    }

    /// <summary>Case (i), violation: the read override only calls the base hook and adds ordering.</summary>
    [Authorize]
    public sealed class BaseOnlyReadScopeFixtureController(
        IEntityQueryService<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int> queryService,
        ILogger<EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>> logger)
        : EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>(queryService, logger)
    {
        protected override async ValueTask<Specification<ControllerConventionFixtureEntity, int>?> GetReadSpecificationAsync(
            CancellationToken cancellationToken) =>
            new NewestFirstOverFixtureSpecification(await base.GetReadSpecificationAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Case (j), violation: the export override only calls the base hook and adds ordering.</summary>
    [Authorize]
    public sealed class BaseOnlyExportScopeFixtureController(
        IEntityQueryService<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int> queryService,
        ILogger<EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>> logger)
        : EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>(queryService, logger)
    {
        protected override Specification<ControllerConventionFixtureEntity, int>? GetExportSpecification() =>
            new NewestFirstOverFixtureSpecification(base.GetExportSpecification());
    }
}
