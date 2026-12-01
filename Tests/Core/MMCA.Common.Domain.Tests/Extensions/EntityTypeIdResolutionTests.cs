using AwesomeAssertions;
using MMCA.Common.Domain.Attributes;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Extensions;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Domain.Tests.Extensions;

/// <summary>
/// The one id reconciliation aggregate factories use (X8, G17-11). Replaces four hand-written
/// spellings, one of which threw InvalidOperationException (<c>id!.Value</c> on a null
/// Nullable) where a Result failure was due.
/// </summary>
public sealed class EntityTypeIdResolutionTests
{
    [IdValueGenerated]
    private sealed class GeneratedIntEntity : AuditableBaseEntity<int>;

    private sealed class AssignedIntEntity : AuditableBaseEntity<int>;

    private sealed class AssignedGuidEntity : AuditableBaseEntity<Guid>;

    [IdValueGenerated]
    private sealed class GeneratedGuidEntity : AuditableBaseEntity<Guid>;

    private sealed class AssignedStringEntity : AuditableBaseEntity<string>;

    [IdValueGenerated]
    private sealed class GeneratedStringEntity : AuditableBaseEntity<string>;

    // -- TryResolveId: generated keys belong to the database --
    [Fact]
    public void TryResolveId_GeneratedType_IgnoresASuppliedId()
    {
        typeof(GeneratedIntEntity).TryResolveId((int?)42, out var resolved, out var error).Should().BeTrue();

        resolved.Should().Be(0);
        error.Should().BeNull();
    }

    [Fact]
    public void TryResolveId_GeneratedType_WithoutAnId_ReturnsDefault()
    {
        typeof(GeneratedIntEntity).TryResolveId((int?)null, out var resolved, out var error).Should().BeTrue();

        resolved.Should().Be(0);
        error.Should().BeNull();
    }

    [Fact]
    public void TryResolveId_AssignedType_UsesTheSuppliedId()
    {
        typeof(AssignedIntEntity).TryResolveId((int?)42, out var resolved, out var error).Should().BeTrue();

        resolved.Should().Be(42);
        error.Should().BeNull();
    }

    [Fact]
    public void TryResolveId_AssignedType_WithoutAnId_FailsWithAnInvariantInsteadOfThrowing()
    {
        typeof(AssignedIntEntity).TryResolveId((int?)null, out var resolved, out var error).Should().BeFalse();

        resolved.Should().Be(0);
        error.Should().NotBeNull();
        error!.Type.Should().Be(ErrorType.Invariant);
        error.Code.Should().Be("AssignedIntEntity.Id.Required");
        error.Target.Should().Be("Id");
    }

    [Fact]
    public void TryResolveId_GuidAlias_AssignedType_UsesTheSuppliedId()
    {
        var id = Guid.NewGuid();

        typeof(AssignedGuidEntity).TryResolveId((Guid?)id, out var resolved, out _).Should().BeTrue();

        resolved.Should().Be(id);
    }

    [Fact]
    public void TryResolveId_GuidAlias_AssignedType_WithoutAnId_Fails()
    {
        typeof(AssignedGuidEntity).TryResolveId((Guid?)null, out var resolved, out var error).Should().BeFalse();

        resolved.Should().Be(Guid.Empty);
        error!.Code.Should().Be("AssignedGuidEntity.Id.Required");
    }

    [Fact]
    public void TryResolveId_StringAlias_AssignedType_UsesTheSuppliedId()
    {
        typeof(AssignedStringEntity).TryResolveId((string?)"key-1", out var resolved, out var error).Should().BeTrue();

        resolved.Should().Be("key-1");
        error.Should().BeNull();
    }

    [Fact]
    public void TryResolveId_StringAlias_AssignedType_WithoutAnId_Fails()
    {
        typeof(AssignedStringEntity).TryResolveId(null, out _, out var error).Should().BeFalse();

        error!.Code.Should().Be("AssignedStringEntity.Id.Required");
    }

    [Fact]
    public void TryResolveId_StringAlias_GeneratedType_IgnoresASuppliedId()
    {
        typeof(GeneratedStringEntity).TryResolveId((string?)"key-1", out var resolved, out var error).Should().BeTrue();

        resolved.Should().BeNull();
        error.Should().BeNull();
    }

    [Fact]
    public void TryResolveId_NonNullableArgument_BindsWithATypedOutVariable()
    {
        // The Store spelling (`isIdValueGenerated ? default : id` over a non-nullable key such as
        // the customer id of a cart): a typed out variable lets the struct overload infer TId.
        typeof(AssignedIntEntity).TryResolveId(7, out int resolved, out _).Should().BeTrue();
        typeof(GeneratedIntEntity).TryResolveId(7, out int generated, out _).Should().BeTrue();

        resolved.Should().Be(7);
        generated.Should().Be(0);
    }

    [Fact]
    public void TryResolveId_FactoryShape_EarlyReturnsTheErrorAsAResult()
    {
        // The shape a factory adopts: optional id parameter in, Result out, no throw.
        CreateIntLike(typeof(AssignedIntEntity), id: null).IsFailure.Should().BeTrue();
        CreateIntLike(typeof(AssignedIntEntity), id: 5).Value.Should().Be(5);
        CreateStringLike(typeof(AssignedStringEntity), id: null).IsFailure.Should().BeTrue();
        CreateStringLike(typeof(AssignedStringEntity), id: "s").Value.Should().Be("s");
    }

    private static Result<int> CreateIntLike(Type entityType, int? id)
        => entityType.TryResolveId(id, out var resolvedId, out var idError)
            ? Result.Success(resolvedId)
            : Result.Failure<int>(idError);

    private static Result<string> CreateStringLike(Type entityType, string? id)
        => entityType.TryResolveId(id, out var resolvedId, out var idError)
            ? Result.Success(resolvedId)
            : Result.Failure<string>(idError);

    // -- TryResolveImportedId: an external key wins even over generation --
    [Fact]
    public void TryResolveImportedId_GeneratedType_KeepsASuppliedId()
    {
        typeof(GeneratedIntEntity).TryResolveImportedId((int?)42, out var resolved, out var error).Should().BeTrue();

        resolved.Should().Be(42);
        error.Should().BeNull();
    }

    [Fact]
    public void TryResolveImportedId_GeneratedType_WithoutAnId_ReturnsDefault()
    {
        typeof(GeneratedIntEntity).TryResolveImportedId((int?)null, out var resolved, out _).Should().BeTrue();

        resolved.Should().Be(0);
    }

    [Fact]
    public void TryResolveImportedId_AssignedType_WithoutAnId_FailsInsteadOfThrowing()
    {
        typeof(AssignedIntEntity).TryResolveImportedId((int?)null, out _, out var error).Should().BeFalse();

        error!.Type.Should().Be(ErrorType.Invariant);
        error.Code.Should().Be("AssignedIntEntity.Id.Required");
    }

    [Fact]
    public void TryResolveImportedId_StringAlias_GeneratedType_KeepsASuppliedId()
    {
        typeof(GeneratedStringEntity).TryResolveImportedId((string?)"ext-9", out var resolved, out _).Should().BeTrue();

        resolved.Should().Be("ext-9");
    }

    [Fact]
    public void TryResolveImportedId_StringAlias_AssignedType_WithoutAnId_Fails() =>
        typeof(AssignedStringEntity).TryResolveImportedId(null, out _, out _).Should().BeFalse();

    // -- ResolveIdOrNewGuid: client-assigned Guid keys --
    [Fact]
    public void ResolveIdOrNewGuid_SuppliedId_Wins()
    {
        var id = Guid.NewGuid();

        typeof(AssignedGuidEntity).ResolveIdOrNewGuid(id).Should().Be(id);
        typeof(GeneratedGuidEntity).ResolveIdOrNewGuid(id).Should().Be(id);
    }

    [Fact]
    public void ResolveIdOrNewGuid_AssignedType_WithoutAnId_MintsADistinctGuid()
    {
        var first = typeof(AssignedGuidEntity).ResolveIdOrNewGuid(null);
        var second = typeof(AssignedGuidEntity).ResolveIdOrNewGuid(null);

        first.Should().NotBe(Guid.Empty);
        second.Should().NotBe(first);
    }

    [Fact]
    public void ResolveIdOrNewGuid_GeneratedType_WithoutAnId_LeavesTheKeyToTheDatabase() =>
        typeof(GeneratedGuidEntity).ResolveIdOrNewGuid(null).Should().Be(Guid.Empty);

    // -- Allocation-free on success: factories call this on every Create --
    [Fact]
    public void TryResolveId_Success_DoesNotAllocate()
    {
        var assigned = typeof(AssignedIntEntity);
        var generated = typeof(GeneratedIntEntity);
        Resolve(assigned, generated);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            Resolve(assigned, generated);
        }

        (GC.GetAllocatedBytesForCurrentThread() - before).Should().Be(0);

        static void Resolve(Type assigned, Type generated)
        {
            _ = assigned.TryResolveId((int?)1, out _, out _);
            _ = generated.TryResolveId((int?)1, out _, out _);
            _ = generated.TryResolveImportedId((int?)null, out _, out _);
            _ = assigned.TryResolveId((string?)"k", out _, out _);
        }
    }
}
