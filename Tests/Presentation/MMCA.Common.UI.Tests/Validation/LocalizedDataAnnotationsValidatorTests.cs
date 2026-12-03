using System.ComponentModel.DataAnnotations;
using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Rendering;
using MMCA.Common.UI.Validation;

namespace MMCA.Common.UI.Tests.Validation;

/// <summary>
/// Pins <see cref="LocalizedDataAnnotationsValidator"/> directly (UI-304): the field-change path, the
/// submit path, re-attaching to a swapped <see cref="EditContext"/>, detaching on dispose, and the
/// documented limitation that the submit pass does not run <see cref="IValidatableObject"/>. The
/// localized happy path through a real page is covered by <c>RegisterFormTests</c>.
/// </summary>
public sealed class LocalizedDataAnnotationsValidatorTests : BunitTestBase
{
    // Not resource keys, so the localizer passes them through unchanged.
    private const string NameMissing = "Test name is missing";
    private const string EmailMissing = "Test email is missing";

    [Fact]
    public void AFieldChange_ValidatesOnlyThatField()
    {
        var model = new PersonModel();
        var context = new EditContext(model);
        RenderHost(context);

        context.NotifyFieldChanged(new FieldIdentifier(model, nameof(PersonModel.Name)));

        context.GetValidationMessages(new FieldIdentifier(model, nameof(PersonModel.Name))).Should().Equal(NameMissing);
        context.GetValidationMessages(new FieldIdentifier(model, nameof(PersonModel.Email))).Should().BeEmpty(
            "only the changed field is validated");
    }

    [Fact]
    public void AFieldChange_AfterTheValueIsFixed_ClearsThatFieldsMessage()
    {
        var model = new PersonModel();
        var context = new EditContext(model);
        RenderHost(context);
        var name = new FieldIdentifier(model, nameof(PersonModel.Name));
        context.NotifyFieldChanged(name);

        model.Name = "Ada";
        context.NotifyFieldChanged(name);

        context.GetValidationMessages(name).Should().BeEmpty();
    }

    [Fact]
    public async Task Submit_ValidatesEveryPublicProperty()
    {
        var model = new PersonModel();
        var context = new EditContext(model);
        RenderHost(context);

        var valid = await SubmitAsync(context);

        valid.Should().BeFalse();
        context.GetValidationMessages().Should().BeEquivalentTo(NameMissing, EmailMissing);
    }

    [Fact]
    public async Task Submit_OnAValidModel_Passes_AndClearsEarlierMessages()
    {
        var model = new PersonModel();
        var context = new EditContext(model);
        RenderHost(context);
        (await SubmitAsync(context)).Should().BeFalse();

        model.Name = "Ada";
        model.Email = "ada@example.com";

        (await SubmitAsync(context)).Should().BeTrue();
        context.GetValidationMessages().Should().BeEmpty();
    }

    // The documented limitation: the submit pass goes property by property, so a whole-object rule
    // the stock DataAnnotationsValidator would run is not run here.
    [Fact]
    public async Task Submit_DoesNotRunIValidatableObject_TheDocumentedLimitation()
    {
        var model = new CrossFieldModel { Password = "same", Confirmation = "different" };
        var context = new EditContext(model);
        RenderHost(context);

        var valid = await SubmitAsync(context);

        valid.Should().BeTrue("IValidatableObject is outside this validator's submit pass; see the type's remarks");
        model.ValidateCalls.Should().Be(0);
    }

    [Fact]
    public async Task ASwappedEditContext_IsAttached_AndTheOldOneIsReleased()
    {
        var oldModel = new PersonModel();
        var oldContext = new EditContext(oldModel);
        var cut = RenderHost(oldContext);
        (await SubmitAsync(oldContext)).Should().BeFalse();

        var newModel = new PersonModel();
        var newContext = new EditContext(newModel);
        cut.Render(p => p.Add(h => h.Context, newContext));

        oldContext.GetValidationMessages().Should().BeEmpty("detaching clears the messages it wrote");
        (await SubmitAsync(oldContext)).Should().BeTrue("the validator no longer listens to the old context");
        (await SubmitAsync(newContext)).Should().BeFalse("the validator listens to the new context");
        newContext.GetValidationMessages().Should().BeEquivalentTo(NameMissing, EmailMissing);
    }

    [Fact]
    public async Task Dispose_DetachesFromTheEditContext()
    {
        var model = new PersonModel();
        var context = new EditContext(model);
        var cut = RenderHost(context);
        (await SubmitAsync(context)).Should().BeFalse();

        cut.Render(p => p.Add(h => h.ShowValidator, false));

        context.GetValidationMessages().Should().BeEmpty("a disposed validator clears what it wrote");
        context.NotifyFieldChanged(new FieldIdentifier(model, nameof(PersonModel.Name)));
        (await SubmitAsync(context)).Should().BeTrue("a disposed validator no longer handles the context's events");
    }

    // The form's submit validation, on each target framework's own API.
#if NET11_0_OR_GREATER
    private static Task<bool> SubmitAsync(EditContext context) => context.ValidateAsync();
#else
    private static Task<bool> SubmitAsync(EditContext context) => Task.FromResult(context.Validate());
#endif

    private IRenderedComponent<ValidatorHost> RenderHost(EditContext context) =>
        Render<ValidatorHost>(p => p.Add(h => h.Context, context));

    /// <summary>A model with two required properties.</summary>
    public sealed class PersonModel
    {
        [Required(ErrorMessage = NameMissing)]
        public string? Name { get; set; }

        [Required(ErrorMessage = EmailMissing)]
        public string? Email { get; set; }
    }

    /// <summary>A model whose only rule is a whole-object one.</summary>
    public sealed class CrossFieldModel : IValidatableObject
    {
        public string? Password { get; set; }

        public string? Confirmation { get; set; }

        public int ValidateCalls { get; private set; }

        public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
        {
            ValidateCalls++;
            if (!string.Equals(Password, Confirmation, StringComparison.Ordinal))
            {
                yield return new ValidationResult("The values differ.", [nameof(Confirmation)]);
            }
        }
    }

    /// <summary>
    /// Cascades <see cref="Context"/> to the validator the way an <c>EditForm</c> does, so a test can
    /// swap the context or remove (and so dispose) the validator by re-rendering.
    /// </summary>
    public sealed class ValidatorHost : ComponentBase
    {
        [Parameter]
        public EditContext Context { get; set; } = default!;

        [Parameter]
        public bool ShowValidator { get; set; } = true;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<CascadingValue<EditContext>>(0);
            builder.AddComponentParameter(1, nameof(CascadingValue<>.Value), Context);
            builder.AddComponentParameter(2, nameof(CascadingValue<>.IsFixed), false);
            builder.AddComponentParameter(3, nameof(CascadingValue<>.ChildContent), (RenderFragment)(inner =>
            {
                if (ShowValidator)
                {
                    inner.OpenComponent<LocalizedDataAnnotationsValidator>(0);
                    inner.CloseComponent();
                }
            }));
            builder.CloseComponent();
        }
    }
}
