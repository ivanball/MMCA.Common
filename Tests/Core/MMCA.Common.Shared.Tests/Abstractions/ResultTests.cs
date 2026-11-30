using System.Reflection;
using AwesomeAssertions;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Shared.Tests.Abstractions;

public class ResultTests
{
    // ── Success ──
    [Fact]
    public void Success_ReturnsSuccessResult()
    {
        var result = Result.Success();

        result.IsSuccess.Should().BeTrue();
        result.IsFailure.Should().BeFalse();
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public void Success_WithValue_ReturnsSuccessResultWithValue()
    {
        var result = Result.Success(42);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(42);
    }

    // ── Failure ──
    [Fact]
    public void Failure_WithError_ReturnsFailureResult()
    {
        var error = Error.Validation("test", "test error");

        var result = Result.Failure(error);

        result.IsFailure.Should().BeTrue();
        result.IsSuccess.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be("test");
    }

    [Fact]
    public void Failure_WithMultipleErrors_ReturnsAllErrors()
    {
        var errors = new[]
        {
            Error.Validation("err1", "first"),
            Error.Validation("err2", "second"),
        };

        var result = Result.Failure(errors);

        result.Errors.Should().HaveCount(2);
    }

    [Fact]
    public void Failure_Generic_ReturnsFailureWithNullValue()
    {
        var result = Result.Failure<int>(Error.Validation("test", "test"));

        result.IsFailure.Should().BeTrue();
        result.Value.Should().Be(default);
    }

    // ── Failure guards: an empty error collection must not produce a "failure" that IsSuccess ──
    [Fact]
    public void Failure_EmptyErrors_ThrowsArgumentException()
    {
        var act = () => Result.Failure(Enumerable.Empty<Error>());

        act.Should().Throw<ArgumentException>()
            .WithMessage("*at least one error*");
    }

    [Fact]
    public void Failure_Generic_EmptyErrors_ThrowsArgumentException()
    {
        var act = () => Result.Failure<int>(Enumerable.Empty<Error>());

        act.Should().Throw<ArgumentException>()
            .WithMessage("*at least one error*");
    }

    // ── Combine ──
    [Fact]
    public void Combine_AllSuccess_ReturnsSuccess()
    {
        var result = Result.Combine(
            Result.Success(),
            Result.Success());

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public void Combine_WithFailures_AggregatesAllErrors()
    {
        var result = Result.Combine(
            Result.Failure(Error.Validation("err1", "first")),
            Result.Success(),
            Result.Failure(Error.Validation("err2", "second")));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().HaveCount(2);
        result.Errors.Should().Contain(e => e.Code == "err1");
        result.Errors.Should().Contain(e => e.Code == "err2");
    }

    [Fact]
    public void Combine_NoArguments_ThrowsArgumentException()
    {
        var act = () => Result.Combine();

        act.Should().Throw<ArgumentException>()
            .WithMessage("*At least one result*");
    }

    // ── TryGetValue ──
    [Fact]
    public void TryGetValue_OnSuccess_ReturnsTrueWithValue()
    {
        var result = Result.Success("value");

        var found = result.TryGetValue(out var value);

        found.Should().BeTrue();
        value.Should().Be("value");
    }

    [Fact]
    public void TryGetValue_OnFailure_ReturnsFalseWithDefault()
    {
        var result = Result.Failure<string>(Error.Validation("err1", "first"));

        var found = result.TryGetValue(out var value);

        found.Should().BeFalse();
        value.Should().BeNull();
    }

    [Fact]
    public void TryGetValue_OnSuccessWithNullableNullValue_ReturnsTrueWithNull()
    {
        var result = Result.Success<string?>(null);

        var found = result.TryGetValue(out var value);

        found.Should().BeTrue();
        value.Should().BeNull();
    }

    // ── Map ──
    [Fact]
    public void Map_OnSuccess_TransformsValue()
    {
        var result = Result.Success(21).Map(v => v * 2);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(42);
    }

    [Fact]
    public void Map_OnFailure_PropagatesErrorsWithoutInvokingMapper()
    {
        var mapperInvoked = false;
        var failure = Result.Failure<int>(Error.Validation("err1", "first"));

        var result = failure.Map(v =>
        {
            mapperInvoked = true;
            return v * 2;
        });

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be("err1");
        mapperInvoked.Should().BeFalse("a failed result must never run the mapping function");
    }

    // ── BindAsync ──
    [Fact]
    public async Task BindAsync_OnSuccess_ChainsToBoundOperation()
    {
        var result = await Result.Success(21)
            .BindAsync(v => Task.FromResult(Result.Success(v * 2)));

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(42);
    }

    [Fact]
    public async Task BindAsync_OnSuccess_PropagatesBoundFailure()
    {
        var result = await Result.Success(21)
            .BindAsync(_ => Task.FromResult(Result.Failure<int>(Error.Validation("bound", "bound failed"))));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be("bound");
    }

    [Fact]
    public async Task BindAsync_OnFailure_ShortCircuitsWithoutInvokingBinder()
    {
        var binderInvoked = false;
        var failure = Result.Failure<int>(Error.Validation("err1", "first"));

        var result = await failure.BindAsync(v =>
        {
            binderInvoked = true;
            return Task.FromResult(Result.Success(v * 2));
        });

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be("err1");
        binderInvoked.Should().BeFalse("a failed result must short-circuit the bound operation");
    }

    // ── Match ──
    [Fact]
    public void Match_OnSuccess_CallsOnSuccessFunc()
    {
        var result = Result.Success(42);

        var output = result.Match(
            onSuccess: v => v * 2,
            onFailure: _ => -1);

        output.Should().Be(84);
    }

    [Fact]
    public void Match_OnFailure_CallsOnFailureFunc()
    {
        var result = Result.Failure<int>(Error.Validation("test", "msg"));

        var output = result.Match(
            onSuccess: v => v * 2,
            onFailure: errors => errors.Count());

        output.Should().Be(1);
    }

    // ── Implicit conversions ──
    [Fact]
    public void ImplicitConversion_FromError_ProducesFailedResult()
    {
        Result result = Error.Forbidden("Access.Denied", "not allowed");

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Type.Should().Be(ErrorType.Forbidden);
    }

    [Fact]
    public void ImplicitConversion_FromError_ProducesFailedTypedResult()
    {
        Result<int> result = Error.NotFoundError("Order.NotFound", "no such order");

        result.IsFailure.Should().BeTrue();
        result.Value.Should().Be(default);
        result.Errors.Should().ContainSingle().Which.Code.Should().Be("Order.NotFound");
    }

    [Fact]
    public void ImplicitConversion_FromValue_ProducesSuccessfulTypedResult()
    {
        Result<int> result = 42;

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(42);
    }

    [Fact]
    public void ImplicitConversion_FromNullValue_ProducesSuccessfulTypedResult()
    {
        Result<string?> result = (string?)null;

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().BeNull();
    }

    [Fact]
    public void FromError_WithNull_ThrowsArgumentNullException()
    {
        var act = () => Result.FromError(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    // ── Result.Match / Bind (non-generic) ──
    [Fact]
    public void NonGenericMatch_OnSuccess_CallsOnSuccessFunc()
    {
        var output = Result.Success().Match(
            onSuccess: () => "ok",
            onFailure: _ => "bad");

        output.Should().Be("ok");
    }

    [Fact]
    public void NonGenericMatch_OnFailure_CallsOnFailureFunc()
    {
        var output = Result.Failure(Error.Conflict("dup", "duplicate")).Match(
            onSuccess: () => "ok",
            onFailure: errors => errors.First().Code);

        output.Should().Be("dup");
    }

    [Fact]
    public void NonGenericBind_OnSuccess_ChainsToBoundOperation()
    {
        var result = Result.Success().Bind(() => Result.Failure(Error.Conflict("bound", "bound failed")));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be("bound");
    }

    [Fact]
    public void NonGenericBind_OnFailure_ShortCircuitsWithoutInvokingBinder()
    {
        var binderInvoked = false;
        var failure = Result.Failure(Error.Validation("err1", "first"));

        var result = failure.Bind(() =>
        {
            binderInvoked = true;
            return Result.Success();
        });

        result.Should().BeSameAs(failure);
        binderInvoked.Should().BeFalse("a failed result must short-circuit the bound operation");
    }

    // ── Bind (generic, sync) ──
    [Fact]
    public void Bind_OnSuccess_ChainsToBoundOperation()
    {
        var result = Result.Success(21).Bind(v => Result.Success(v * 2));

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(42);
    }

    [Fact]
    public void Bind_OnFailure_ShortCircuitsWithoutInvokingBinder()
    {
        var binderInvoked = false;
        var failure = Result.Failure<int>(Error.Validation("err1", "first"));

        var result = failure.Bind(v =>
        {
            binderInvoked = true;
            return Result.Success(v * 2);
        });

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be("err1");
        binderInvoked.Should().BeFalse();
    }

    // ── Sealed construction: only the factories and Result<T> build a Result ──
    [Fact]
    public void Result_ExposesNoPublicOrProtectedConstructor()
    {
        var constructors = typeof(Result).GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        constructors.Should().NotContain(
            static c => c.IsPublic || c.IsFamily || c.IsFamilyOrAssembly,
            "a subclass outside the assembly could otherwise bypass the failure guards");
    }

    [Fact]
    public void Result_ExposesNoProtectedAddErrors()
    {
        var addErrors = typeof(Result).GetMethod("AddErrors", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        addErrors.Should().NotBeNull();
        (addErrors!.IsPublic || addErrors.IsFamily || addErrors.IsFamilyOrAssembly).Should().BeFalse(
            "appending errors to an existing Result would let a success turn into a failure after the fact");
    }
}
