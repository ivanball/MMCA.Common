using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.API.Concurrency;
using MMCA.Common.API.Controllers;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.Settings;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Crud;
using MMCA.Common.Application.UseCases.Crud.Scoping;
using MMCA.Common.Domain.Specifications;
using MMCA.Common.Shared.Abstractions;
using Moq;

namespace MMCA.Common.API.Tests.Controllers.WriteScope;

/// <summary>
/// STRIDE-E-003, controller side: with an <see cref="IEntityScopeProvider{TEntity, TIdentifierType}"/>
/// registered, the read endpoints filter by its scope and the built-in writes send the command with
/// no pre-check read, because the handler applies the same scope in its own load (one query).
/// </summary>
public sealed class ProviderWriteScopeTests
{
    private static readonly byte[] IfMatchToken = [4, 2];

    private readonly Mock<IEntityQueryService<TestAggregateEntity, TestCrudDTO, int>> _queryService = new();
    private readonly Mock<ICommandHandler<UpdateEntityCommand<TestAggregateEntity, TestUpdateRequest, int>, Result<TestCrudDTO>>> _updateHandler = new();
    private readonly Mock<ICommandHandler<DeleteEntityCommand<TestAggregateEntity, int>, Result>> _deleteHandler = new();
    private readonly InlineSpecification<TestAggregateEntity, int> _scope = new(e => e.Id % 2 == 1);

    public ProviderWriteScopeTests()
    {
        _updateHandler
            .Setup(h => h.HandleAsync(It.IsAny<UpdateEntityCommand<TestAggregateEntity, TestUpdateRequest, int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(new TestCrudDTO { Id = 2 }));
        _deleteHandler
            .Setup(h => h.HandleAsync(It.IsAny<DeleteEntityCommand<TestAggregateEntity, int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
    }

    [Fact]
    public async Task TheDefaultReadScope_IsTheRegisteredProvidersScope()
    {
        var sut = CreateController(withProvider: true);

        (await sut.ReadScopeAsync()).Should().BeSameAs(_scope, "reads and writes share one scope");
    }

    [Fact]
    public async Task TheDefaultReadScope_WithNoProvider_StaysUnscoped()
    {
        var sut = CreateController(withProvider: false);

        (await sut.ReadScopeAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Writes_WithAProviderRegistered_SendTheCommandWithNoPreCheckRead()
    {
        var sut = CreateController(withProvider: true);

        ActionResult deleted = await sut.DeleteAsync(2, CancellationToken.None);
        ActionResult<TestCrudDTO> updated = await sut.UpdateAsync(2, new TestUpdateRequest(), CancellationToken.None);

        deleted.Should().BeOfType<NoContentResult>();
        updated.Result.Should().BeOfType<OkObjectResult>();
        _queryService.VerifyNoOtherCalls();
        _deleteHandler.Verify(
            h => h.HandleAsync(It.Is<DeleteEntityCommand<TestAggregateEntity, int>>(c => c.Id == 2), It.IsAny<CancellationToken>()),
            Times.Once,
            "the handler refuses an out-of-scope id in the query that loads it");
    }

    [Fact]
    public async Task ACustomAction_CallingTheScopeCheck_StillChecks_AsDefenseInDepth()
    {
        _queryService
            .Setup(q => q.GetByIdAsync(
                It.Is<EntityByIdRequest<TestAggregateEntity, int>>(r => r.Id == 2
                    && !r.IncludeFKs
                    && !r.IncludeChildren
                    && r.Specification == _scope
                    && r.Fields == null),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<object>(Error.NotFoundError("Test.NotFound", "Entity not found")));
        var sut = CreateController(withProvider: true);

        ActionResult? refusal = await sut.CustomActionScopeCheckAsync(2);

        refusal.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    private ProviderScopedController CreateController(bool withProvider)
    {
        var services = new ServiceCollection();
        services.AddSingleton(Options.Create(new ApplicationSettings { MaxPageSize = 100 }));
        if (withProvider)
        {
            var provider = new Mock<IEntityScopeProvider<TestAggregateEntity, int>>();
            provider.Setup(p => p.GetScopeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_scope);
            services.AddSingleton(provider.Object);
        }

        var httpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        httpContext.Items[SupportsIfMatchAttribute.TokenItemKey] = IfMatchToken;

        return new ProviderScopedController(
            _queryService.Object,
            new Mock<ICommandHandler<TestCreateRequest, Result<TestCrudDTO>>>().Object,
            _updateHandler.Object,
            _deleteHandler.Object,
            new Mock<ILogger<EntityControllerBase<TestAggregateEntity, TestCrudDTO, int>>>().Object)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}

/// <summary>A CRUD controller that overrides no scope hook, so the default lookup decides.</summary>
public sealed class ProviderScopedController(
    IEntityQueryService<TestAggregateEntity, TestCrudDTO, int> queryService,
    ICommandHandler<TestCreateRequest, Result<TestCrudDTO>> createHandler,
    ICommandHandler<UpdateEntityCommand<TestAggregateEntity, TestUpdateRequest, int>, Result<TestCrudDTO>> updateHandler,
    ICommandHandler<DeleteEntityCommand<TestAggregateEntity, int>, Result> deleteHandler,
    ILogger<EntityControllerBase<TestAggregateEntity, TestCrudDTO, int>> logger)
    : CrudEntityControllerBase<TestAggregateEntity, TestCrudDTO, int, TestCreateRequest, TestUpdateRequest>(
        queryService, createHandler, updateHandler, deleteHandler, logger)
{
    /// <summary>Exposes the read scope the default hook resolves.</summary>
    /// <returns>The scope.</returns>
    public ValueTask<Specification<TestAggregateEntity, int>?> ReadScopeAsync() =>
        GetReadSpecificationAsync(CancellationToken.None);

    /// <summary>What a custom write action runs before loading an entity by id.</summary>
    /// <param name="id">The target's identifier.</param>
    /// <returns>The refusal, or <see langword="null"/>.</returns>
    public Task<ActionResult?> CustomActionScopeCheckAsync(int id) =>
        RefuseOutOfScopeWriteAsync(id, CancellationToken.None);
}
