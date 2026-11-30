using MMCA.Common.Architecture.Tests.ValidationCodeFixtures;
using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Governance.Contracts;

/// <summary>
/// Self-test for the validation wire-code rule shipped in <c>MMCA.Common.Testing.Architecture</c>
/// (<see cref="ValidationErrorCodeTestsBase"/>). It points a map at THIS assembly, whose
/// <c>ValidationCodeFixtures</c> compile every shape, and pins each behaviour: a validator returning
/// the raw FluentValidation code fails, a forwarder of the raw code fails, a hand-built failure with
/// a raw code fails, an error code reading as a validator name fails, and a proper code passes.
/// </summary>
public sealed class ValidationErrorCodeFitnessTests
{
    private readonly FixtureModuleMap _map = new();

    [Fact]
    public void ValidatorReturningTheRawFluentValidationCode_IsFlagged()
    {
        var message = Violations();

        message.Should().Contain(nameof(RawDefaultCodeValidator));
        message.Should().Contain("NotEmptyValidator");
    }

    [Fact]
    public void ForwarderOfTheRawFluentValidationCode_IsFlagged() =>
        Violations().Should().Contain(
            nameof(RawCodeForwarder),
            "reading ValidationFailure.ErrorCode outside ToErrors puts the raw default code on the wire");

    [Fact]
    public void HandBuiltFailureWithARawCode_IsFlagged() =>
        Violations().Should().Contain(nameof(HandBuiltFailures));

    [Fact]
    public void ErrorCodeReadingAsAValidatorName_IsFlagged() =>
        Violations().Should().Contain("Tickets.EmailValidator");

    [Fact]
    public void ProperCode_IsNotFlagged() =>
        Violations().Should().NotContain(nameof(WellCodedValidator));

    private string Violations()
    {
        var act = () => ArchitectureRules.ValidationErrorCodesAreNotValidatorNames(_map);

        return act.Should().Throw<XunitException>().Which.Message;
    }

    private sealed class FixtureModuleMap : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Common";

        protected override IEnumerable<LayerRef> DefineLayers() =>
        [
            Module("SignUp", Layer.Application, typeof(RawDefaultCodeValidator).Assembly),
        ];
    }
}
