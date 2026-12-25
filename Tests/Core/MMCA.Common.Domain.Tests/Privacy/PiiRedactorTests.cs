using System.Reflection;
using AwesomeAssertions;
using MMCA.Common.Domain.Attributes;
using MMCA.Common.Domain.Privacy;

namespace MMCA.Common.Domain.Tests.Privacy;

/// <summary>
/// Tests for <see cref="PiiRedactor"/>: <see cref="PiiRedactor.HasPii"/> recognizes a type that declares a
/// <see cref="PiiAttribute"/> member (an override of one included) and nothing else, and the type exposes only
/// that check and the <see cref="PiiRedactor.RedactedToken"/> placeholder the audit trail writes.
/// </summary>
public sealed class PiiRedactorTests
{
    private sealed class Subject
    {
        public int Id { get; init; } = 42;

        [Pii]
        public string Email { get; init; } = "jane@example.com";

        [Pii]
        public string FullName { get; init; } = "Jane Roe";

        public string City { get; init; } = "Atlanta";
    }

    private sealed class NoPii
    {
        public string Name { get; init; } = "public-content";
    }

    private class PiiBase
    {
        [Pii]
        public virtual string Email { get; set; } = "base@example.com";
    }

    private sealed class PiiOverride : PiiBase
    {
        // Overridden WITHOUT repeating [Pii]: the marker on the base declaration must still count.
        public override string Email { get; set; } = "derived@example.com";
    }

    // L43
    [Fact]
    public void HasPii_IsTrue_ForAnOverrideOfABasePiiPropertyWithoutTheMarker() =>
        PiiRedactor.HasPii(typeof(PiiOverride)).Should().BeTrue();

    [Fact]
    public void HasPii_IsTrue_WhenTypeDeclaresPiiProperty() =>
        PiiRedactor.HasPii(typeof(Subject)).Should().BeTrue();

    [Fact]
    public void HasPii_IsFalse_WhenTypeHasNoPiiProperty() =>
        PiiRedactor.HasPii(typeof(NoPii)).Should().BeFalse();

    private sealed class InternalPii
    {
        [Pii]
        internal string Email { get; init; } = "jane@example.com";
    }

    private class PrivatePii
    {
        [Pii]
        private string Email { get; init; } = "jane@example.com";

        public override string ToString() => Email.Length > 0 ? "has an email" : "has none";
    }

    private sealed class InheritsPrivatePii : PrivatePii;

    // The audit trail records every mapped property, so the marker counts whatever the visibility.
    [Theory]
    [InlineData(typeof(InternalPii))]
    [InlineData(typeof(PrivatePii))]
    [InlineData(typeof(InheritsPrivatePii))]
    public void HasPii_IsTrue_WhenTheMarkedPropertyIsNotPublic(Type type) =>
        PiiRedactor.HasPii(type).Should().BeTrue();

    private sealed class OnlySensitive
    {
        public int Id { get; init; } = 7;

        [Sensitive]
        public string ApiKey { get; init; } = "secret-value";
    }

    // Run 12: [Sensitive] marks a credential, not personal data, so it must not feed the PII paths.
    [Fact]
    public void HasPii_IsFalse_WhenTheOnlyMarkedMemberIsSensitive() =>
        PiiRedactor.HasPii(typeof(OnlySensitive)).Should().BeFalse();

    [Fact]
    public void PiiRedactor_ExposesOnlyHasPiiAndTheRedactedToken() =>
        typeof(PiiRedactor).GetMembers(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Select(static m => m.Name)
            .Should().BeEquivalentTo(nameof(PiiRedactor.HasPii), nameof(PiiRedactor.RedactedToken));
}
