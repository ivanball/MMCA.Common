using AwesomeAssertions;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Shared.Tests;

/// <summary>
/// Pins the surface removed because nothing used it, so a later change cannot bring it back
/// unnoticed: the never-thrown domain exceptions (the whole Exceptions namespace), the date and time
/// range value objects (the whole ValueObjects.Time namespace), the identifier parsing helper
/// DomainHelper (the whole Extensions namespace) and the phone number value object.
/// </summary>
public sealed class RemovedSurfaceTests
{
    private static readonly Type[] SharedTypes = typeof(Result).Assembly.GetTypes();

    [Theory]
    [InlineData("MMCA.Common.Shared.Exceptions")]
    [InlineData("MMCA.Common.Shared.ValueObjects.Time")]
    [InlineData("MMCA.Common.Shared.Extensions")]
    public void SharedAssembly_HasNoTypeInTheRemovedNamespace(string removedNamespace) =>
        SharedTypes.Where(t => string.Equals(t.Namespace, removedNamespace, StringComparison.Ordinal))
            .Select(static t => t.FullName)
            .Should().BeEmpty();

    [Fact]
    public void SharedAssembly_HasNoPhoneValueObject() =>
        SharedTypes.Select(static t => t.Name)
            .Should().NotContain(static name => name.StartsWith("Phone", StringComparison.Ordinal));
}
