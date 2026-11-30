using System.Globalization;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.API.ModelBinders;
using MMCA.Common.API.Tests.Controllers;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.Interfaces.Navigation;
using MMCA.Common.Application.Services.Navigation;
using MMCA.Common.Application.Services.Query;
using Moq;

namespace MMCA.Common.API.Tests.ModelBinders;

/// <summary>
/// A request carrying more filters than the framework honors is refused with a 400 and the
/// <c>Filter.TooMany</c> code. Dropping the surplus silently returned a WIDER result set than the
/// caller asked for, with a 200.
/// </summary>
public sealed class QueryFilterModelBinderMaxFiltersTests
{
    [Fact]
    public async Task Binder_KeepsEveryCompleteFilter_PastTheCap()
    {
        var context = CreateBindingContext(FilterQuery(QueryFilterModelBinder.MaxFilters + 1));

        await new QueryFilterModelBinder().BindModelAsync(context);

        var filters = context.Result.Model as Dictionary<string, (string Operator, string Value)>;
        filters.Should().HaveCount(QueryFilterModelBinder.MaxFilters + 1, "the surplus must reach validation, not vanish");
    }

    [Fact]
    public async Task GetAllPaged_WithOneFilterPastTheCap_Returns400WithFilterTooMany()
    {
        var bindingContext = CreateBindingContext(FilterQuery(QueryFilterModelBinder.MaxFilters + 1));
        await new QueryFilterModelBinder().BindModelAsync(bindingContext);
        var filters = (Dictionary<string, (string Operator, string Value)>)bindingContext.Result.Model!;

        var controller = CreateController(CreateRealQueryService());

        var result = await controller.GetAllAsync(
            pageNumber: 1,
            pageSize: 10,
            filters: filters,
            cancellationToken: CancellationToken.None);

        var objectResult = result.Result.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var problem = objectResult.Value.Should().BeOfType<ProblemDetails>().Subject;
        JsonSerializer.Serialize(problem.Extensions["errors"]).Should().Contain("Filter.TooMany");
    }

    [Fact]
    public async Task GetAllPaged_AtTheCap_IsNotRefusedForCount()
    {
        var bindingContext = CreateBindingContext(FilterQuery(QueryFilterModelBinder.MaxFilters));
        await new QueryFilterModelBinder().BindModelAsync(bindingContext);
        var filters = (Dictionary<string, (string Operator, string Value)>)bindingContext.Result.Model!;

        var controller = CreateController(CreateRealQueryService());

        var result = await controller.GetAllAsync(
            pageNumber: 1,
            pageSize: 10,
            filters: filters,
            cancellationToken: CancellationToken.None);

        // The fifty names are unknown properties, so the request still fails, but for that reason.
        var objectResult = result.Result.Should().BeAssignableTo<ObjectResult>().Subject;
        var problem = objectResult.Value.Should().BeOfType<ProblemDetails>().Subject;
        JsonSerializer.Serialize(problem.Extensions["errors"]).Should().NotContain("Filter.TooMany");
    }

    private static QueryString FilterQuery(int count) =>
        new("?" + string.Join('&', Enumerable.Range(0, count)
            .Select(i => string.Create(CultureInfo.InvariantCulture, $"filters[Field{i}].operator=eq&filters[Field{i}].value={i}"))));

    private static DefaultModelBindingContext CreateBindingContext(QueryString queryString)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.QueryString = queryString;

        var bindingContext = new Mock<DefaultModelBindingContext> { CallBase = true }.Object;
        bindingContext.ActionContext = new ActionContext(
            httpContext,
            new Microsoft.AspNetCore.Routing.RouteData(),
            new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor());

        return bindingContext;
    }

    /// <summary>
    /// The real query service, so the refusal comes from the framework's own validation. Every
    /// collaborator is a mock: validation fails before any of them is asked for data.
    /// </summary>
    private static EntityQueryService<TestEntity, TestDTO, int> CreateRealQueryService()
    {
        var navigationMetadataProvider = new Mock<INavigationMetadataProvider>();
        navigationMetadataProvider
            .Setup(p => p.BuildIncludes<TestEntity>(It.IsAny<bool>(), It.IsAny<bool>()))
            .Returns(new NavigationMetadata());

        return new EntityQueryService<TestEntity, TestDTO, int>(
            Mock.Of<IUnitOfWork>(),
            navigationMetadataProvider.Object,
            Mock.Of<IEntityQueryPipeline>(MockBehavior.Strict),
            Mock.Of<IEntityDTOMapper<TestEntity, TestDTO, int>>(),
            Mock.Of<INavigationPopulator<TestEntity>>());
    }

    private static TestEntityController CreateController(IEntityQueryService<TestEntity, TestDTO, int> queryService) =>
        new(queryService, Mock.Of<ILogger<MMCA.Common.API.Controllers.EntityControllerBase<TestEntity, TestDTO, int>>>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() },
            },
        };
}
