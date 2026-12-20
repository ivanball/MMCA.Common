using System.Reflection;
using System.Text.Json;
using Asp.Versioning;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.API.Controllers.Restore;
using MMCA.Common.API.Idempotency;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Crud.Restore;
using MMCA.Common.Application.UseCases.Crud.Scoping;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.DTOs;
using Moq;

namespace MMCA.Common.API.Tests.Controllers.Restore;

/// <summary>
/// The removed-rows controller base: the restore answers 204 or the failure's Problem Details, the
/// removed read answers 200 with the handler's page, and the routing, idempotency and authorization
/// attributes a derived controller inherits. Both actions are fail-closed: with no
/// <see cref="IEntityScopeProvider{TEntity, TIdentifierType}"/> registered and no opt-in through
/// <c>AllowUnscopedRestore</c>, they answer 403 <c>Restore.RowScopeRequired</c> without calling a handler.
/// </summary>
public sealed class RemovedEntityControllerBaseTests
{
    private readonly Mock<IQueryHandler<
        GetRemovedEntitiesQuery<RestorableApiAggregate, RestorableApiDTO, int>,
        Result<PagedCollectionResult<RemovedEntityDTO<RestorableApiDTO>>>>> _removedHandler = new();

    private readonly Mock<ICommandHandler<RestoreEntityCommand<RestorableApiAggregate, int>, Result>> _restoreHandler = new();

    private readonly Mock<IEntityScopeProvider<RestorableApiAggregate, int>> _scopeProvider = new();

    // -- RestoreAsync --
    [Fact]
    public async Task RestoreAsync_Success_Returns204_AndSendsTheCommandForTheId()
    {
        using var cts = new CancellationTokenSource();
        _restoreHandler
            .Setup(h => h.HandleAsync(It.IsAny<RestoreEntityCommand<RestorableApiAggregate, int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());

        ActionResult result = await CreateController().RestoreAsync(5, cts.Token);

        result.Should().BeOfType<NoContentResult>().Which.StatusCode.Should().Be(StatusCodes.Status204NoContent);
        _restoreHandler.Verify(
            h => h.HandleAsync(new RestoreEntityCommand<RestorableApiAggregate, int>(5), cts.Token),
            Times.Once);
    }

    [Fact]
    public async Task RestoreAsync_NotFound_Returns404ProblemDetails()
    {
        _restoreHandler
            .Setup(h => h.HandleAsync(It.IsAny<RestoreEntityCommand<RestorableApiAggregate, int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.NotFound.For<RestorableApiAggregate>("RestoreEntityHandler")));

        ActionResult result = await CreateController().RestoreAsync(99, TestContext.Current.CancellationToken);

        var objectResult = result.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        objectResult.Value.Should().BeOfType<ProblemDetails>()
            .Which.Status.Should().Be(StatusCodes.Status404NotFound);
    }

    // -- GetRemovedAsync --
    [Fact]
    public async Task GetRemovedAsync_Success_Returns200_WithTheHandlersPage()
    {
        using var cts = new CancellationTokenSource();
        var page = new PagedCollectionResult<RemovedEntityDTO<RestorableApiDTO>>(
            [new RemovedEntityDTO<RestorableApiDTO> { Item = new RestorableApiDTO { Id = 4 }, DeletedOn = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), DeletedBy = 3 }],
            new PaginationMetadata(totalItemCount: 26, pageSize: 25, currentPage: 2));
        _removedHandler
            .Setup(h => h.HandleAsync(
                It.IsAny<GetRemovedEntitiesQuery<RestorableApiAggregate, RestorableApiDTO, int>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(page));

        ActionResult<PagedCollectionResult<RemovedEntityDTO<RestorableApiDTO>>> result =
            await CreateController().GetRemovedAsync(page: 2, pageSize: 25, cancellationToken: cts.Token);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.StatusCode.Should().Be(StatusCodes.Status200OK);
        ok.Value.Should().BeSameAs(page);
        _removedHandler.Verify(
            h => h.HandleAsync(new GetRemovedEntitiesQuery<RestorableApiAggregate, RestorableApiDTO, int>(2, 25), cts.Token),
            Times.Once);
    }

    [Fact]
    public async Task GetRemovedAsync_Failure_ReturnsTheFailuresProblemDetails()
    {
        _removedHandler
            .Setup(h => h.HandleAsync(
                It.IsAny<GetRemovedEntitiesQuery<RestorableApiAggregate, RestorableApiDTO, int>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<PagedCollectionResult<RemovedEntityDTO<RestorableApiDTO>>>(
                Error.Forbidden("Restorable.Forbidden", "Not allowed.")));

        ActionResult<PagedCollectionResult<RemovedEntityDTO<RestorableApiDTO>>> result =
            await CreateController().GetRemovedAsync(cancellationToken: TestContext.Current.CancellationToken);

        var objectResult = result.Result.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        objectResult.Value.Should().BeOfType<ProblemDetails>();
    }

    // -- Row scope: fail-closed with no provider and no opt-in --
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetRemovedAsync_NoScopeProvider_NotOptedIn_Returns403RowScopeRequired_AndCallsNoHandler(bool hasRequestServices)
    {
        SetUpSucceedingHandlers();
        await using ServiceProvider services = new ServiceCollection().BuildServiceProvider();

        ActionResult<PagedCollectionResult<RemovedEntityDTO<RestorableApiDTO>>> result =
            await CreateUnscopedController(hasRequestServices ? services : null)
                .GetRemovedAsync(cancellationToken: TestContext.Current.CancellationToken);

        ShouldBeRowScopeRefusal(result.Result);
        VerifyNoHandlerCalled();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoreAsync_NoScopeProvider_NotOptedIn_Returns403RowScopeRequired_AndCallsNoHandler(bool hasRequestServices)
    {
        SetUpSucceedingHandlers();
        await using ServiceProvider services = new ServiceCollection().BuildServiceProvider();

        ActionResult result = await CreateUnscopedController(hasRequestServices ? services : null)
            .RestoreAsync(5, TestContext.Current.CancellationToken);

        ShouldBeRowScopeRefusal(result);
        VerifyNoHandlerCalled();
    }

    // -- Row scope: the opt-in restores today's behavior --
    [Fact]
    public async Task BothActions_NoScopeProvider_OptedIn_BehaveAsToday()
    {
        var page = SetUpSucceedingHandlers();
        await using ServiceProvider services = new ServiceCollection().BuildServiceProvider();

        ActionResult restored = await CreateController(services).RestoreAsync(7, TestContext.Current.CancellationToken);
        ActionResult<PagedCollectionResult<RemovedEntityDTO<RestorableApiDTO>>> removed =
            await CreateController(services).GetRemovedAsync(cancellationToken: TestContext.Current.CancellationToken);

        restored.Should().BeOfType<NoContentResult>().Which.StatusCode.Should().Be(StatusCodes.Status204NoContent);
        _restoreHandler.Verify(
            h => h.HandleAsync(new RestoreEntityCommand<RestorableApiAggregate, int>(7), It.IsAny<CancellationToken>()),
            Times.Once);
        var ok = removed.Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.StatusCode.Should().Be(StatusCodes.Status200OK);
        ok.Value.Should().BeSameAs(page);
    }

    // -- Row scope: a registered provider is honored by the handlers, not consulted by the controller --
    [Fact]
    public async Task RestoreAsync_ScopeProviderRegistered_NotOptedIn_Returns204_AndLeavesTheProviderToTheHandler()
    {
        SetUpSucceedingHandlers();
        await using ServiceProvider services = ServicesWithScopeProvider();

        ActionResult result = await CreateUnscopedController(services).RestoreAsync(5, TestContext.Current.CancellationToken);

        result.Should().BeOfType<NoContentResult>().Which.StatusCode.Should().Be(StatusCodes.Status204NoContent);
        _restoreHandler.Verify(
            h => h.HandleAsync(new RestoreEntityCommand<RestorableApiAggregate, int>(5), It.IsAny<CancellationToken>()),
            Times.Once);
        _scopeProvider.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetRemovedAsync_ScopeProviderRegistered_NotOptedIn_Returns200_AndLeavesTheProviderToTheHandler()
    {
        var page = SetUpSucceedingHandlers();
        await using ServiceProvider services = ServicesWithScopeProvider();

        ActionResult<PagedCollectionResult<RemovedEntityDTO<RestorableApiDTO>>> result =
            await CreateUnscopedController(services).GetRemovedAsync(page: 2, pageSize: 25, cancellationToken: TestContext.Current.CancellationToken);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.StatusCode.Should().Be(StatusCodes.Status200OK);
        ok.Value.Should().BeSameAs(page);
        _removedHandler.Verify(
            h => h.HandleAsync(new GetRemovedEntitiesQuery<RestorableApiAggregate, RestorableApiDTO, int>(2, 25), It.IsAny<CancellationToken>()),
            Times.Once);
        _scopeProvider.VerifyNoOtherCalls();
    }

    // -- Row scope: the opt-in property --
    [Fact]
    public void AllowUnscopedRestore_IsProtectedVirtual_AndDefaultsToFalse()
    {
        PropertyInfo open = typeof(RemovedEntityControllerBase<,,>)
            .GetProperty("AllowUnscopedRestore", BindingFlags.Instance | BindingFlags.NonPublic)!;
        open.Should().NotBeNull();
        MethodInfo getter = open.GetMethod!;
        getter.IsFamily.Should().BeTrue("the property is protected");
        getter.IsVirtual.Should().BeTrue();
        getter.IsFinal.Should().BeFalse("a derived controller must be able to override it");
        open.SetMethod.Should().BeNull();

        PropertyInfo closed = typeof(RemovedEntityControllerBase<RestorableApiAggregate, RestorableApiDTO, int>)
            .GetProperty("AllowUnscopedRestore", BindingFlags.Instance | BindingFlags.NonPublic)!;
        closed.GetValue(CreateUnscopedController(services: null)).Should().Be(false, "the base is fail-closed");
        closed.GetValue(CreateController()).Should().Be(true, "the public fixture opts in");

        RemovedEntityControllerBase<RestorableApiAggregate, RestorableApiDTO, int>.RowScopeRequiredErrorCode
            .Should().Be("Restore.RowScopeRequired");
    }

    // -- Attributes --
    [Fact]
    public void Attributes_AuthorizeOnTheClass_PostRestoreIsIdempotent_GetIsHttpGet()
    {
        var type = typeof(RemovedEntityControllerBase<,,>);

        type.GetCustomAttributes<AuthorizeAttribute>(inherit: true).Should().NotBeEmpty();

        MethodInfo restore = type.GetMethod("RestoreAsync")!;
        restore.GetCustomAttributes<HttpPostAttribute>().Should().ContainSingle()
            .Which.Template.Should().Be("{id}/restore");
        restore.GetCustomAttributes<IdempotentAttribute>().Should().ContainSingle();

        MethodInfo removed = type.GetMethod("GetRemovedAsync")!;
        removed.GetCustomAttributes<HttpGetAttribute>().Should().ContainSingle();
    }

    private static void ShouldBeRowScopeRefusal(ActionResult? result)
    {
        var objectResult = result.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        var problem = objectResult.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(StatusCodes.Status403Forbidden);
        JsonSerializer.Serialize(problem.Extensions["errors"]).Should()
            .Contain(RemovedEntityControllerBase<RestorableApiAggregate, RestorableApiDTO, int>.RowScopeRequiredErrorCode);
    }

    private PagedCollectionResult<RemovedEntityDTO<RestorableApiDTO>> SetUpSucceedingHandlers()
    {
        var page = new PagedCollectionResult<RemovedEntityDTO<RestorableApiDTO>>(
            [new RemovedEntityDTO<RestorableApiDTO> { Item = new RestorableApiDTO { Id = 4 }, DeletedOn = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), DeletedBy = 3 }],
            new PaginationMetadata(totalItemCount: 1, pageSize: 50, currentPage: 1));
        _removedHandler
            .Setup(h => h.HandleAsync(
                It.IsAny<GetRemovedEntitiesQuery<RestorableApiAggregate, RestorableApiDTO, int>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(page));
        _restoreHandler
            .Setup(h => h.HandleAsync(It.IsAny<RestoreEntityCommand<RestorableApiAggregate, int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
        return page;
    }

    private void VerifyNoHandlerCalled()
    {
        _removedHandler.Verify(
            h => h.HandleAsync(
                It.IsAny<GetRemovedEntitiesQuery<RestorableApiAggregate, RestorableApiDTO, int>>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        _restoreHandler.Verify(
            h => h.HandleAsync(It.IsAny<RestoreEntityCommand<RestorableApiAggregate, int>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private ServiceProvider ServicesWithScopeProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_scopeProvider.Object);
        return services.BuildServiceProvider();
    }

    private RestorableApiController CreateController(IServiceProvider? services = null) =>
        new(_removedHandler.Object, _restoreHandler.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = CreateHttpContext(services) },
        };

    private UnscopedRestorableController CreateUnscopedController(IServiceProvider? services) =>
        new(_removedHandler.Object, _restoreHandler.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = CreateHttpContext(services) },
        };

    private static DefaultHttpContext CreateHttpContext(IServiceProvider? services)
    {
        var httpContext = new DefaultHttpContext();
        if (services is not null)
        {
            httpContext.RequestServices = services;
        }

        return httpContext;
    }

    /// <summary>
    /// A derived controller that does NOT opt in through <c>AllowUnscopedRestore</c>. It is nested and
    /// private, so no test host scanning this assembly discovers it as a controller.
    /// </summary>
    private sealed class UnscopedRestorableController(
        IQueryHandler<
            GetRemovedEntitiesQuery<RestorableApiAggregate, RestorableApiDTO, int>,
            Result<PagedCollectionResult<RemovedEntityDTO<RestorableApiDTO>>>> removedHandler,
        ICommandHandler<RestoreEntityCommand<RestorableApiAggregate, int>, Result> restoreHandler)
        : RemovedEntityControllerBase<RestorableApiAggregate, RestorableApiDTO, int>(removedHandler, restoreHandler);
}

/// <summary>
/// A one-line derived controller, as a consumer writes it: the route and the API version are the
/// consumer's part, and a public controller in this assembly is discovered by every test host that
/// scans it, so it must be attribute routed. It opts in through <c>AllowUnscopedRestore</c>, so with
/// no scope provider registered both actions still call their handlers.
/// </summary>
[ApiVersion("1.0")]
[Route("Restorables/Removed")]
public sealed class RestorableApiController(
    IQueryHandler<
        GetRemovedEntitiesQuery<RestorableApiAggregate, RestorableApiDTO, int>,
        Result<PagedCollectionResult<RemovedEntityDTO<RestorableApiDTO>>>> removedHandler,
    ICommandHandler<RestoreEntityCommand<RestorableApiAggregate, int>, Result> restoreHandler)
    : RemovedEntityControllerBase<RestorableApiAggregate, RestorableApiDTO, int>(removedHandler, restoreHandler)
{
    /// <inheritdoc />
    protected override bool AllowUnscopedRestore => true;
}

/// <summary>An aggregate that publishes <see cref="IReactivatable"/>.</summary>
public sealed class RestorableApiAggregate : AuditableAggregateRootEntity<int>, IReactivatable
{
    public Result Reactivate() => Undelete();
}

/// <summary>The DTO of <see cref="RestorableApiAggregate"/>.</summary>
public sealed record RestorableApiDTO : IBaseDTO<int>
{
    public required int Id { get; init; }
}
