using AwesomeAssertions;
using MMCA.Common.Application.UseCases.Decorators;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.Tests.Decorators;

/// <summary>
/// The one failure holder every short-circuiting decorator shares (G5-4): it builds the factory on
/// first use, so an unsupported result type fails at the short-circuit, never at resolve time.
/// </summary>
public sealed class ResultFailureTests
{
    private static readonly Error Denied = Error.Forbidden("Test.Denied", "denied");

    [Fact]
    public void From_CreatesANonGenericFailure()
    {
        var result = ResultFailure<Result>.From([Denied]);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Should().Be(Denied);
    }

    [Fact]
    public void From_CreatesAGenericFailure()
    {
        var result = ResultFailure<Result<int>>.From([Denied]);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Should().Be(Denied);
    }

    [Fact]
    public void From_WithAnUnsupportedResultType_ThrowsAtTheCall_NotAsATypeInitializationFailure()
    {
        var act = () => ResultFailure<string>.From([Denied]);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*does not support TResult type*System.String*");
    }
}
