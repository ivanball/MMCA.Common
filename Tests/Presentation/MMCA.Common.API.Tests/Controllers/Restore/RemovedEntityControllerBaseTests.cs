using System.Reflection;
using Asp.Versioning;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using MMCA.Common.API.Controllers.Restore;
using MMCA.Common.API.Idempotency;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Crud.Restore;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.DTOs;
using Moq;

namespace MMCA.Common.API.Tests.Controllers.Restore;

/// <summary>
/// The removed-rows controller base: the restore answers 204 or the failure's Problem Details, the
/// removed read answers 200 with the handler's page, and the routing, idempotency and authorization
/// attributes a derived controller inherits.
/// </summary>
public sealed class RemovedEntityControllerBaseTests
{
    private readonly Mock<IQueryHandler<
        GetRemovedEntitiesQuery<RestorableApiAggregate, RestorableApiDTO, int>,
        Result<PagedCollectionResult<RemovedEntityDTO<RestorableApiDTO>>>>> _removedHandler = new();

    private readonly Mock<ICommandHandler<RestoreEntityCommand<RestorableApiAggregate, int>, Result>> _restoreHandler = new();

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

    private RestorableApiController CreateController() =>
        new(_removedHandler.Object, _restoreHandler.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
}

/// <summary>
/// A one-line derived controller, as a consumer writes it: the route and the API version are the
/// consumer's part, and a public controller in this assembly is discovered by every test host that
/// scans it, so it must be attribute routed.
/// </summary>
[ApiVersion("1.0")]
[Route("Restorables/Removed")]
public sealed class RestorableApiController(
    IQueryHandler<
        GetRemovedEntitiesQuery<RestorableApiAggregate, RestorableApiDTO, int>,
        Result<PagedCollectionResult<RemovedEntityDTO<RestorableApiDTO>>>> removedHandler,
    ICommandHandler<RestoreEntityCommand<RestorableApiAggregate, int>, Result> restoreHandler)
    : RemovedEntityControllerBase<RestorableApiAggregate, RestorableApiDTO, int>(removedHandler, restoreHandler);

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
