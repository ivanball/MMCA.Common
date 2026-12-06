using AwesomeAssertions;
using MMCA.Common.Domain.Invariants;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Domain.Tests.Invariants;

/// <summary>
/// The strict end-after-start pair (predicate plus invariant, plain and nullable) and the
/// absolute-https URL invariant.
/// </summary>
public sealed class CommonInvariantsRangeAndHttpsTests
{
    private static readonly DateTime Start = new(2026, 12, 5, 9, 0, 0, DateTimeKind.Utc);

    // -- IsEndAfterStart --
    [Fact]
    public void IsEndAfterStart_EndAfterStart_IsTrue() =>
        CommonInvariants.IsEndAfterStart(Start, Start.AddMinutes(1)).Should().BeTrue();

    [Fact]
    public void IsEndAfterStart_EqualValues_IsFalse() =>
        CommonInvariants.IsEndAfterStart(Start, Start).Should().BeFalse("a zero-length range is what the strict check refuses");

    [Fact]
    public void IsEndAfterStart_EndBeforeStart_IsFalse() =>
        CommonInvariants.IsEndAfterStart(Start, Start.AddMinutes(-1)).Should().BeFalse();

    [Fact]
    public void IsEndAfterStart_Nullable_EitherSideNull_IsTrue()
    {
        CommonInvariants.IsEndAfterStart<DateTime>(null, Start).Should().BeTrue();
        CommonInvariants.IsEndAfterStart<DateTime>(Start, null).Should().BeTrue();
        CommonInvariants.IsEndAfterStart<DateTime>(null, null).Should().BeTrue();
    }

    [Fact]
    public void IsEndAfterStart_Nullable_BothSet_IsStrict()
    {
        DateTimeOffset? start = new DateTimeOffset(Start);

        CommonInvariants.IsEndAfterStart(start, start.Value.AddSeconds(1)).Should().BeTrue();
        CommonInvariants.IsEndAfterStart(start, start).Should().BeFalse();
        CommonInvariants.IsEndAfterStart(start, start.Value.AddSeconds(-1)).Should().BeFalse();
    }

    // -- EnsureEndIsAfterStart --
    [Fact]
    public void EnsureEndIsAfterStart_EndAfterStart_ReturnsSuccess() =>
        CommonInvariants.EnsureEndIsAfterStart(Start, Start.AddHours(1), "Code", "Message", "Source", "Target")
            .IsSuccess.Should().BeTrue();

    [Fact]
    public void EnsureEndIsAfterStart_EqualValues_ReturnsInvariantError()
    {
        Result result = CommonInvariants.EnsureEndIsAfterStart(Start, Start, "Session.Duration.Invalid", "Message", "Create", "endsAt");

        result.IsFailure.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be("Session.Duration.Invalid");
        error.Type.Should().Be(ErrorType.Invariant);
        error.Source.Should().Be("Create");
        error.Target.Should().Be("endsAt");
    }

    [Fact]
    public void EnsureEndIsAfterStart_Nullable_OpenRange_ReturnsSuccess() =>
        CommonInvariants.EnsureEndIsAfterStart<DateTime>(Start, null, "Code", "Message", "Source", "Target")
            .IsSuccess.Should().BeTrue();

    [Fact]
    public void EnsureEndIsAfterStart_Nullable_EqualValues_ReturnsInvariantError()
    {
        DateTime? start = Start;

        Result result = CommonInvariants.EnsureEndIsAfterStart(start, start, "Code", "Message", "Source", "Target");

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Type.Should().Be(ErrorType.Invariant);
    }

    [Fact]
    public void EnsureEndIsNotBeforeStart_StillAcceptsEqualValues() =>
        CommonInvariants.EnsureEndIsNotBeforeStart(Start, Start, "Code", "Message", "Source", "Target")
            .IsSuccess.Should().BeTrue("the non-strict sibling is unchanged");

    // -- EnsureUrlIsAbsoluteHttps --
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://cdn.example.com/p.png")]
    public void EnsureUrlIsAbsoluteHttps_AbsentOrAbsoluteHttps_ReturnsSuccess(string? url) =>
        CommonInvariants.EnsureUrlIsAbsoluteHttps(url, "Code", "Message", "Source", "Target")
            .IsSuccess.Should().BeTrue();

    [Theory]
    [InlineData("http://cdn.example.com/p.png")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:image/png;base64,AAAA")]
    [InlineData("p.png")]
    [InlineData(" ")]
    public void EnsureUrlIsAbsoluteHttps_AnythingElse_ReturnsInvariantError(string url)
    {
        Result result = CommonInvariants.EnsureUrlIsAbsoluteHttps(url, "Speaker.ProfilePicture.Invalid", "Message", "Create", "profilePicture");

        result.IsFailure.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be("Speaker.ProfilePicture.Invalid");
        error.Type.Should().Be(ErrorType.Invariant);
    }

    [Fact]
    public void EnsureUrlIsWellFormed_StillAcceptsHttp() =>
        CommonInvariants.EnsureUrlIsWellFormed("http://cdn.example.com/p.png", "Code", "Message", "Source", "Target")
            .IsSuccess.Should().BeTrue("the http-or-https sibling is unchanged");
}
