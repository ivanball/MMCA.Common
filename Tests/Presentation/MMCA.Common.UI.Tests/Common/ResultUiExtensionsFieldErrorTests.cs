using AwesomeAssertions;
using Microsoft.Extensions.Localization;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Http;
using MMCA.Common.UI.Common;
using Moq;

namespace MMCA.Common.UI.Tests.Common;

/// <summary>
/// <see cref="ResultUiExtensions.FieldErrorMessage"/>: which errors of a refusal stand beside a form
/// field and in what words. The refusals of the API are parsed from its wire bodies by
/// <see cref="ProblemDetailsResultReader"/>, the way a page receives them.
/// </summary>
public sealed class ResultUiExtensionsFieldErrorTests
{
    private const string Field = "Name";

    // What the API's DbUpdateExceptionHandler answers for a stale version without an If-Match header.
    private const string StaleVersionBody =
        """{"title":"Database Update Exception","status":409,"detail":"A data conflict occurred. Please retry or contact support."}""";

    // What [SupportsIfMatch] answers for a stale version: its error names a source, and no target.
    private const string PreconditionFailedBody =
        """{"title":"Precondition failed","status":412,"detail":"The resource changed since the version named in the If-Match header. Re-read it and retry.","errors":[{"code":"Concurrency.PreconditionFailed","message":"The resource changed since the version named in the If-Match header.","type":"Conflict","source":"SupportsIfMatchAttribute","target":null}]}""";

    private const string TakenBody =
        """{"title":"Conflict","status":409,"errors":[{"code":"Product.Name.Taken","message":"A product with this name already exists.","type":"Conflict","source":"CreateAsync","target":"Name"}]}""";

    // == Which errors belong to the field ==
    [Theory]
    [InlineData(ErrorType.Validation)]
    [InlineData(ErrorType.Invariant)]
    [InlineData(ErrorType.Conflict)]
    public void AnErrorThatNamesTheField_StandsBesideIt(ErrorType type) =>
        Failure(On("Name", "Too long.", type)).FieldErrorMessage(Field).Should().Be("Too long.");

    [Fact]
    public void AnErrorOfAnyOtherType_IsLeftOut_ThoughItNamesTheField()
    {
        var others = Enum.GetValues<ErrorType>()
            .Except([ErrorType.Validation, ErrorType.Invariant, ErrorType.Conflict])
            .ToList();

        others.Should().NotBeEmpty();
        others.Should().AllSatisfy(type =>
            Failure(On("Name", "Not about what was typed.", type)).FieldErrorMessage(Field).Should().BeNull($"{type} is not about the typed value"));
    }

    [Theory]
    [InlineData("Name")]
    [InlineData("name")]
    [InlineData("NAME")]
    [InlineData("Request.Name")]
    [InlineData("request.name")]
    [InlineData("Command.Request.Name")]
    [InlineData("Lines[0].Name")]
    public void TheLastDottedPartOfTheTarget_IsComparedIgnoringCase(string target) =>
        Failure(On(target, "Too long.")).FieldErrorMessage(Field).Should().Be("Too long.");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Description")]
    [InlineData("LastName")]
    [InlineData("NameSuffix")]
    [InlineData("Name.First")]
    [InlineData("Name.")]
    public void ATargetWithAnotherLastPart_IsNotTheField(string? target) =>
        Failure(On(target, "Too long.")).FieldErrorMessage(Field).Should().BeNull();

    [Fact]
    public void ASuccess_HasNoMessage()
    {
        Result.Success().FieldErrorMessage(Field).Should().BeNull();
        Result.Success("Name").FieldErrorMessage(Field).Should().BeNull();
    }

    // == The composed text ==
    [Fact]
    public void SeveralMessages_AreJoinedByASpace_DistinctAndInTheOrderOfTheApi()
    {
        var result = Failure(
            On("Name", "Zulu first.", ErrorType.Validation),
            On("Description", "Somebody else's."),
            On("name", "Alpha second.", ErrorType.Conflict),
            On("Request.Name", "Zulu first.", ErrorType.Invariant),
            On("Name", "Mike third.", ErrorType.Invariant));

        result.FieldErrorMessage(Field).Should().Be("Zulu first. Alpha second. Mike third.");
    }

    [Fact]
    public void BlankMessages_AreLeftOut()
    {
        Failure(On("Name", " "), On("Name", "Too long."), On("Name", string.Empty))
            .FieldErrorMessage(Field).Should().Be("Too long.");
        Failure(On("Name", " "), On("Name", string.Empty))
            .FieldErrorMessage(Field).Should().BeNull("a field with nothing to say shows no empty message");
    }

    [Fact]
    public void ALocalizer_TranslatesAKnownKey_AndPassesUnknownTextThrough()
    {
        var result = Failure(On("Name", "Product.Name.TooLong"), On("Name", "Already in Spanish."));

        result.FieldErrorMessage(Field, Localizer("Product.Name.TooLong", "Demasiado largo."))
            .Should().Be("Demasiado largo. Already in Spanish.");
        result.FieldErrorMessage(Field).Should().Be("Product.Name.TooLong Already in Spanish.", "without a localizer every message is verbatim");
    }

    [Fact]
    public void TwoKeysWithOneTranslation_ShowItOnce() =>
        Failure(On("Name", "Product.Name.TooLong"), On("Name", "Demasiado largo."))
            .FieldErrorMessage(Field, Localizer("Product.Name.TooLong", "Demasiado largo."))
            .Should().Be("Demasiado largo.");

    // == Refusals as the API sends them ==
    [Theory]
    [InlineData(409, StaleVersionBody)]
    [InlineData(409, null)]
    [InlineData(412, PreconditionFailedBody)]
    [InlineData(412, null)]
    public void AStaleVersion_NeverStandsBesideAField_AndStaysInTheGeneralMessage(int status, string? body)
    {
        var result = ProblemDetailsResultReader.ToFailureResult(status, body);

        foreach (var field in new[] { "Name", "Version", "RowVersion", "SupportsIfMatchAttribute", "PreconditionFailed", "409", "412" })
        {
            result.FieldErrorMessage(field).Should().BeNull($"a stale version is not about {field}");
        }

        result.LocalizedErrorMessage().Should().NotBeNullOrWhiteSpace("the page still says it above the form");
    }

    [Theory]
    [InlineData(409, StaleVersionBody)]
    [InlineData(412, PreconditionFailedBody)]
    public void AStaleVersion_IsStillFoundAsAConflict(int status, string body) =>
        ProblemDetailsResultReader.ToFailureResult(status, body).HasErrorType(ErrorType.Conflict).Should().BeTrue();

    [Theory]
    [InlineData(409, "\"status\":409")]
    [InlineData(412, "\"status\":412")]
    public void AValueAlreadyTaken_StandsBesideItsField_AlsoWhenTheRequestCarriedIfMatch(int status, string statusMember)
    {
        // [SupportsIfMatch] rewrites the status of a refused conflict to 412 and leaves its errors alone.
        var body = TakenBody.Replace("\"status\":409", statusMember, StringComparison.Ordinal);

        var result = ProblemDetailsResultReader.ToFailureResult(status, body);

        result.FieldErrorMessage(Field).Should().Be("A product with this name already exists.");
        result.FieldErrorMessage("Description").Should().BeNull();
    }

    [Fact]
    public void AValidationDictionary_IsReadByItsPropertyPaths()
    {
        const string body =
            """{"title":"One or more validation errors occurred.","status":400,"errors":{"Request.Name":["Too long.","No digits."],"Request.Price":["Must be positive."]}}""";

        var result = ProblemDetailsResultReader.ToFailureResult(400, body);

        result.FieldErrorMessage("Name").Should().Be("Too long. No digits.");
        result.FieldErrorMessage("Price").Should().Be("Must be positive.");
    }

    private static Error On(string? target, string message, ErrorType type = ErrorType.Validation) =>
        new("Test.Code", message, type, "Test", target);

    private static Result Failure(params Error[] errors) => Result.Failure(errors);

    private static IStringLocalizer Localizer(string key, string translation)
    {
        var localizer = new Mock<IStringLocalizer>();
        localizer.Setup(l => l[It.IsAny<string>()]).Returns((string name) => new LocalizedString(name, name, resourceNotFound: true));
        localizer.Setup(l => l[key]).Returns(new LocalizedString(key, translation, resourceNotFound: false));
        return localizer.Object;
    }
}
