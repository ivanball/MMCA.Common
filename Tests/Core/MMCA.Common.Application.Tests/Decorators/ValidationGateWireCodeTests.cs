using AwesomeAssertions;
using FluentValidation;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Decorators;
using MMCA.Common.Application.Validation;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.Tests.Decorators;

/// <summary>
/// The wire code a validation failure answers under, as the validation gate both decorators share
/// produces it (CQ-1, CQ-6). A default-coded rule answers under ONE code whether its validator ran
/// over the bare request, over the command through the framework bridge, or over the command through
/// an explicit command validator that nests the request validator: the leading <c>Request.</c> segment
/// is dropped from a synthesized code only, while <see cref="Error.Target"/> keeps the full path. A
/// failure with no code at all is given one instead of reaching the wire empty.
/// </summary>
public sealed class ValidationGateWireCodeTests
{
    // -- CQ-1: one code per rule, whichever validator ran it --
    [Fact]
    public async Task RequestValidator_OverTheBareRequest_AnswersUnderThePropertyCode()
    {
        var errors = await ValidateAsync(new SignUpRequest(string.Empty, "Ann"), new SignUpRequestValidator());

        var error = errors.Should().ContainSingle().Which;
        error.Code.Should().Be("Email.Required");
        error.Target.Should().Be("Email");
    }

    [Fact]
    public async Task FrameworkBridge_OverTheCommand_AnswersUnderTheSameCode_AndKeepsTheFullTarget()
    {
        var bridge = new CommandRequestValidator<SignUpCommand, SignUpRequest>([new SignUpRequestValidator()]);

        var errors = await ValidateAsync(new SignUpCommand(new SignUpRequest(string.Empty, "Ann")), bridge);

        var error = errors.Should().ContainSingle().Which;
        error.Code.Should().Be("Email.Required", "the bridge must not change the code a client switches on");
        error.Target.Should().Be("Request.Email", "the target keeps the path the validator reported");
    }

    [Fact]
    public async Task ExplicitCommandValidator_NestingTheRequestValidator_AnswersUnderTheSameCode()
    {
        var errors = await ValidateAsync(
            new SignUpCommand(new SignUpRequest(string.Empty, "Ann")),
            new ExplicitSignUpCommandValidator());

        errors.Select(e => e.Code).Should().BeEquivalentTo("Email.Required");
    }

    [Fact]
    public async Task NestedPropertyPath_UnderARequestWrappingCommand_DropsOnlyTheLeadingSegment()
    {
        var bridge = new CommandRequestValidator<SignUpCommand, SignUpRequest>([new NestedNameValidator()]);

        var errors = await ValidateAsync(new SignUpCommand(new SignUpRequest("a@b.c", new string('x', 20))), bridge);

        errors.Should().ContainSingle().Which.Code.Should().Be("Name.MaxLength");
    }

    [Fact]
    public async Task RuleOnTheRequestPropertyItself_KeepsTheRequestSegment()
    {
        var errors = await ValidateAsync(new SignUpCommand(null!), new RequestPresenceValidator());

        errors.Should().ContainSingle().Which.Code.Should().Be(
            "Request.Required", "the path is the property itself, not a segment in front of a request property");
    }

    [Fact]
    public async Task ExplicitCode_UnderARequestWrappingCommand_PassesThroughUnchanged()
    {
        var errors = await ValidateAsync(
            new SignUpCommand(new SignUpRequest(string.Empty, "Ann")),
            new ExplicitCodeCommandValidator());

        errors.Should().ContainSingle().Which.Code.Should().Be("Request.Email.Custom",
            "a code the rule set explicitly is a contract and is never rewritten");
    }

    [Fact]
    public async Task CommandThatWrapsNoRequest_KeepsARequestPrefixedPath()
    {
        var errors = await ValidateAsync(new PlainCommand(new SignUpRequest(string.Empty, "Ann")), new PlainCommandValidator());

        errors.Should().ContainSingle().Which.Code.Should().Be("Request.Email.Required",
            "only an ICommandWithRequest command carries the bridge segment");
    }

    // -- CQ-6: a failure with no code still answers under a code --
    [Fact]
    public async Task FailureWithNoCode_OnAProperty_AnswersUnderPropertyInvalid()
    {
        var errors = await ValidateAsync(new SignUpRequest("a@b.c", "Ann"), new CustomFailureValidator(propertyName: "Name"));

        errors.Should().ContainSingle().Which.Code.Should().Be("Name.Invalid");
    }

    [Fact]
    public async Task FailureWithNoCode_AndNoProperty_AnswersUnderInvalid()
    {
        var errors = await ValidateAsync(new SignUpRequest("a@b.c", "Ann"), new CustomFailureValidator(propertyName: string.Empty));

        errors.Should().ContainSingle().Which.Code.Should().Be("Invalid");
    }

    [Fact]
    public async Task FailureWithNoCode_UnderARequestWrappingCommand_DropsTheRequestSegmentToo()
    {
        var bridge = new CommandRequestValidator<SignUpCommand, SignUpRequest>([new CustomFailureValidator(propertyName: "Name")]);

        var errors = await ValidateAsync(new SignUpCommand(new SignUpRequest("a@b.c", "Ann")), bridge);

        var error = errors.Should().ContainSingle().Which;
        error.Code.Should().Be("Name.Invalid");
        error.Target.Should().Be("Request.Name", "the failure was reported under the bridge path");
    }

    private static async Task<List<Error>> ValidateAsync<T>(T request, IValidator<T> validator) =>
        await ValidationGate.ValidateAsync(request, [validator], CancellationToken.None) ?? [];

    public sealed record SignUpRequest(string Email, string Name);

    public sealed record SignUpCommand(SignUpRequest Request) : ICommandWithRequest<SignUpRequest>;

    /// <summary>Carries a property named Request but is not an ICommandWithRequest command.</summary>
    public sealed record PlainCommand(SignUpRequest Request);

    private sealed class SignUpRequestValidator : AbstractValidator<SignUpRequest>
    {
        public SignUpRequestValidator() => RuleFor(r => r.Email).NotEmpty();
    }

    private sealed class NestedNameValidator : AbstractValidator<SignUpRequest>
    {
        public NestedNameValidator() => RuleFor(r => r.Name).MaximumLength(10);
    }

    /// <summary>The ADC shape: an explicit command validator that nests the request validator.</summary>
    private sealed class ExplicitSignUpCommandValidator : AbstractValidator<SignUpCommand>
    {
        public ExplicitSignUpCommandValidator() => RuleFor(c => c.Request).SetValidator(new SignUpRequestValidator());
    }

    private sealed class RequestPresenceValidator : AbstractValidator<SignUpCommand>
    {
        public RequestPresenceValidator() => RuleFor(c => c.Request).NotNull();
    }

    private sealed class ExplicitCodeCommandValidator : AbstractValidator<SignUpCommand>
    {
        public ExplicitCodeCommandValidator() =>
            RuleFor(c => c.Request.Email).NotEmpty().WithErrorCode("Request.Email.Custom");
    }

    private sealed class PlainCommandValidator : AbstractValidator<PlainCommand>
    {
        public PlainCommandValidator() => RuleFor(c => c.Request).SetValidator(new SignUpRequestValidator());
    }

    /// <summary>A Custom rule that adds a failure and sets no code, the shape CQ-6 covers.</summary>
    private sealed class CustomFailureValidator : AbstractValidator<SignUpRequest>
    {
        public CustomFailureValidator(string propertyName) =>
            RuleFor(r => r).Custom((_, context) =>
            {
                if (propertyName.Length == 0)
                {
                    context.AddFailure(new FluentValidation.Results.ValidationFailure(string.Empty, "Something is wrong."));
                }
                else
                {
                    context.AddFailure(propertyName, "Something is wrong.");
                }
            });
    }
}
