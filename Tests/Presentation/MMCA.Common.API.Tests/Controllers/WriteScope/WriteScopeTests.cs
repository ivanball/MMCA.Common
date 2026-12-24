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
using MMCA.Common.Domain.Specifications;
using MMCA.Common.Shared.Abstractions;
using Moq;

namespace MMCA.Common.API.Tests.Controllers.WriteScope;

/// <summary>
/// The built-in update and delete honor the read scope: a caller whose read specification excludes
/// an entity gets the same 404 a read would answer, and the command is never sent.
/// </summary>
public sealed class WriteScopeTests
{
    private static readonly byte[] IfMatchToken = [4, 2];

    private readonly Mock<IEntityQueryService<TestAggregateEntity, TestCrudDTO, int>> _queryServiceMock = new();
    private readonly Mock<ICommandHandler<TestCreateRequest, Result<TestCrudDTO>>> _createHandlerMock = new();
    private readonly Mock<ICommandHandler<UpdateEntityCommand<TestAggregateEntity, TestUpdateRequest, int>, Result<TestCrudDTO>>> _updateHandlerMock = new();
    private readonly Mock<ICommandHandler<DeleteEntityCommand<TestAggregateEntity, int>, Result>> _deleteHandlerMock = new();
    private readonly Mock<ILogger<EntityControllerBase<TestAggregateEntity, TestCrudDTO, int>>> _loggerMock = new();

    public WriteScopeTests()
    {
        _updateHandlerMock
            .Setup(h => h.HandleAsync(
                It.IsAny<UpdateEntityCommand<TestAggregateEntity, TestUpdateRequest, int>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(new TestCrudDTO { Id = 2 }));
        _deleteHandlerMock
            .Setup(h => h.HandleAsync(
                It.IsAny<DeleteEntityCommand<TestAggregateEntity, int>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
    }

    private static Specification<TestAggregateEntity, int> OwnRows() =>
        new InlineSpecification<TestAggregateEntity, int>(e => e.Id % 2 == 1);

    private void SetupScopedLookup(bool found) =>
        _queryServiceMock
            .Setup(q => q.GetByIdAsync(
                It.Is<EntityByIdRequest<TestAggregateEntity, int>>(r => r.Specification != null),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(found
                ? Result.Success<object>(new TestCrudDTO { Id = 1 })
                : Result.Failure<object>(Error.NotFoundError("Test.NotFound", "Entity not found")));

    private ScopedWriteController CreateController(
        Specification<TestAggregateEntity, int>? specification,
        bool scopeWrites = true)
    {
        var services = new ServiceCollection();
        services.AddSingleton(Options.Create(new ApplicationSettings { MaxPageSize = 100 }));
        var httpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        httpContext.Items[SupportsIfMatchAttribute.TokenItemKey] = IfMatchToken;

        return new ScopedWriteController(
            _queryServiceMock.Object,
            _createHandlerMock.Object,
            _updateHandlerMock.Object,
            _deleteHandlerMock.Object,
            _loggerMock.Object,
            specification,
            scopeWrites)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    [Fact]
    public async Task DeleteAsync_OutOfScope_Returns404_AndSendsNoCommand()
    {
        SetupScopedLookup(found: false);
        ScopedWriteController sut = CreateController(OwnRows());

        ActionResult result = await sut.DeleteAsync(2, CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(
            StatusCodes.Status404NotFound,
            because: "a write outside the read scope answers what a read would, without confirming the id exists");
        _deleteHandlerMock.Verify(
            h => h.HandleAsync(It.IsAny<DeleteEntityCommand<TestAggregateEntity, int>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task UpdateAsync_OutOfScope_Returns404_AndSendsNoCommand()
    {
        SetupScopedLookup(found: false);
        ScopedWriteController sut = CreateController(OwnRows());

        ActionResult<TestCrudDTO> result = await sut.UpdateAsync(2, new TestUpdateRequest(), CancellationToken.None);

        result.Result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        _updateHandlerMock.Verify(
            h => h.HandleAsync(
                It.IsAny<UpdateEntityCommand<TestAggregateEntity, TestUpdateRequest, int>>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DeleteAsync_InScope_LooksUpThroughTheSpecification_ThenDeletes()
    {
        SetupScopedLookup(found: true);
        Specification<TestAggregateEntity, int> specification = OwnRows();
        ScopedWriteController sut = CreateController(specification);

        ActionResult result = await sut.DeleteAsync(1, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        _queryServiceMock.Verify(
            q => q.GetByIdAsync(
                It.Is<EntityByIdRequest<TestAggregateEntity, int>>(r => r.Id == 1
                    && !r.IncludeFKs
                    && !r.IncludeChildren
                    && r.Specification == specification
                    && r.Fields == null),
                It.IsAny<CancellationToken>()),
            Times.Once);
        _deleteHandlerMock.Verify(
            h => h.HandleAsync(
                It.Is<DeleteEntityCommand<TestAggregateEntity, int>>(c => c.Id == 1),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task UpdateAsync_InScope_Updates()
    {
        SetupScopedLookup(found: true);
        ScopedWriteController sut = CreateController(OwnRows());

        ActionResult<TestCrudDTO> result = await sut.UpdateAsync(1, new TestUpdateRequest(), CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        _updateHandlerMock.Verify(
            h => h.HandleAsync(
                It.IsAny<UpdateEntityCommand<TestAggregateEntity, TestUpdateRequest, int>>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Writes_WithANullSpecification_CostNoExtraRead()
    {
        ScopedWriteController sut = CreateController(specification: null);

        await sut.DeleteAsync(2, CancellationToken.None);
        await sut.UpdateAsync(2, new TestUpdateRequest(), CancellationToken.None);

        _queryServiceMock.VerifyNoOtherCalls();
        _deleteHandlerMock.Verify(
            h => h.HandleAsync(It.IsAny<DeleteEntityCommand<TestAggregateEntity, int>>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Writes_WhenTheControllerOptsOut_SkipTheScopeCheck()
    {
        SetupScopedLookup(found: false);
        ScopedWriteController sut = CreateController(OwnRows(), scopeWrites: false);

        ActionResult deleted = await sut.DeleteAsync(2, CancellationToken.None);
        ActionResult<TestCrudDTO> updated = await sut.UpdateAsync(2, new TestUpdateRequest(), CancellationToken.None);

        deleted.Should().BeOfType<NoContentResult>(because: "the opt-out restores the earlier unscoped write");
        updated.Result.Should().BeOfType<OkObjectResult>();
        _queryServiceMock.VerifyNoOtherCalls();
    }
}

/// <summary>A CRUD controller whose read scope and write-scope opt-out are set by the test.</summary>
public sealed class ScopedWriteController(
    IEntityQueryService<TestAggregateEntity, TestCrudDTO, int> queryService,
    ICommandHandler<TestCreateRequest, Result<TestCrudDTO>> createHandler,
    ICommandHandler<UpdateEntityCommand<TestAggregateEntity, TestUpdateRequest, int>, Result<TestCrudDTO>> updateHandler,
    ICommandHandler<DeleteEntityCommand<TestAggregateEntity, int>, Result> deleteHandler,
    ILogger<EntityControllerBase<TestAggregateEntity, TestCrudDTO, int>> logger,
    Specification<TestAggregateEntity, int>? specification,
    bool scopeWrites)
    : CrudEntityControllerBase<TestAggregateEntity, TestCrudDTO, int, TestCreateRequest, TestUpdateRequest>(
        queryService, createHandler, updateHandler, deleteHandler, logger)
{
    /// <inheritdoc />
    protected override bool ScopeWritesToReadSpecification => scopeWrites;

    /// <inheritdoc />
    protected override ValueTask<Specification<TestAggregateEntity, int>?> GetReadSpecificationAsync(
        CancellationToken cancellationToken) => ValueTask.FromResult(specification);
}
