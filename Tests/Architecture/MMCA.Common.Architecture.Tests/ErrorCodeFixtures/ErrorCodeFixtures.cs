using System.Globalization;
using MMCA.Common.Application.Extensions;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Domain.Invariants;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Architecture.Tests.ErrorCodeFixtures;

/// <summary>
/// Compiled <c>Error</c> construction sites for <c>ErrorCatalogFitnessTests</c>. The rule reads codes
/// out of IL, so the catalog it must judge is compiled here: well-formed codes, a cross-type
/// collision, an unprefixed code, one code reused across two branches of a single type, a shared
/// framework static, and a code built at run time that no static scan can read.
/// </summary>
internal static class TicketErrors
{
    internal static Error NotFound() => Error.NotFoundError("Tickets.NotFound", "Ticket not found");

    internal static Error AlreadyClosed() => Error.Conflict("Tickets.AlreadyClosed", "Ticket already closed");
}

/// <summary>Ships the same code from a second type: the collision the uniqueness rule catches.</summary>
internal static class DuplicateTicketErrors
{
    internal static Error NotFound() => Error.NotFoundError("Tickets.NotFound", "The ticket is missing");
}

/// <summary>
/// Reuses one code across two branches of the same type. One error with two exits is not a collision,
/// so the uniqueness rule must stay silent about it.
/// </summary>
internal static class TwoBranchTicketErrors
{
    internal static Error Invalid(bool alternate) =>
        alternate
            ? Error.Validation("Tickets.Invalid", "Alternate reason")
            : Error.Validation("Tickets.Invalid", "Primary reason");
}

/// <summary>Carries no module prefix, so the prefix rule must flag it.</summary>
internal static class UnprefixedErrors
{
    internal static Error Broken() => Error.Validation("SomethingBroke", "No module prefix at all");
}

/// <summary>
/// Builds its code at run time. The code argument is not a literal, so the rule reports the site as
/// UNVERIFIABLE instead of guessing.
/// </summary>
internal static class DynamicErrors
{
    internal static Error For(string entity) => Error.Validation("Tickets." + entity, "Built at run time");
}

/// <summary>Reuses a generic framework static, which the allowed-shared-codes list exempts.</summary>
internal static class SharedCodeErrors
{
    internal static Error Missing() => Error.NotFoundError("Error.NotFound", "Generic shared code");
}

/// <summary>
/// Reuses the same framework static from a second type, so only the allowed-shared-codes list keeps
/// the code out of the uniqueness report.
/// </summary>
internal static class SecondSharedCodeErrors
{
    internal static Error Missing() => Error.NotFoundError("Error.NotFound", "Generic shared code, second owner");
}

/// <summary>
/// Builds its code through <c>Error.TooManyRequests</c>, so the catalog must read that factory like
/// every other code-first one: the code carries no module prefix and the prefix rule must flag it.
/// </summary>
internal static class ThrottledErrors
{
    internal static Error TooFast() => Error.TooManyRequests("TooFast", "Slow down");
}

/// <summary>
/// Builds one code through each of the other code-first factories. The codes carry no module prefix,
/// so the prefix rule must name every one of them.
/// </summary>
internal static class RefusalErrors
{
    internal static Error NotSignedIn() => Error.Unauthorized("RefusedUnauthorized", "Sign in first");

    internal static Error NotAllowed() => Error.Forbidden("RefusedForbidden", "Not allowed");

    internal static Error NotProcessable() => Error.UnprocessableEntity("RefusedUnprocessable", "Cannot be processed");

    internal static Error NotReachable() => Error.Unavailable("RefusedUnavailable", "Try again later");

    internal static Error NotExpected() => Error.Unexpected("RefusedUnexpected", "Something went wrong");
}

/// <summary>
/// Hands its codes to the framework's <c>CommonInvariants.Ensure*</c> helpers, which build the
/// <c>Error.Invariant</c> inside MMCA.Common.Domain: the catalog must still read each code from this
/// type's IL. One code collides with <see cref="SubjectErrors"/>, one (through a generic helper)
/// carries no module prefix, and one unprefixed code is followed by an interpolated message, which
/// compiles to a string handler between the code and the call.
/// </summary>
internal static class TicketInvariants
{
    internal static Result EnsureSubject(string subject) =>
        CommonInvariants.EnsureStringIsNotEmpty(subject, "Tickets.Subject.Empty", "Subject is required", nameof(EnsureSubject), "Subject");

    internal static Result EnsureSubjectLength(string subject) =>
        CommonInvariants.EnsureStringMaxLength(subject, 200, "Tickets.Subject.TooLong", "Subject is too long", nameof(EnsureSubjectLength), "Subject");

    internal static Result EnsureId(int id) =>
        CommonInvariants.EnsureIdIsNotDefault(id, "TicketIdMissing", "Id is required", nameof(EnsureId), "Id");

    internal static Result EnsureSubjectWithin(string subject, int limit) =>
        CommonInvariants.EnsureStringMaxLength(subject, limit, "SubjectOverLimit", string.Create(CultureInfo.InvariantCulture, $"Subject must be at most {limit} characters"), nameof(EnsureSubjectWithin), "Subject");
}

/// <summary>
/// Hands its code to the framework's <c>RequireUserId</c> caller guard, which builds the
/// <c>Error</c> inside MMCA.Common.Application: the catalog must still read the code from this type's
/// IL. The code carries no module prefix, so the prefix rule must flag it.
/// </summary>
internal static class CallerGuardErrors
{
    internal static Result<UserIdentifierType> RequireCaller(ICurrentUserService currentUserService) =>
        currentUserService.RequireUserId("CallerMissing");
}

/// <summary>
/// Guards a second per-user operation with the same caller-guard code, so the code has two owning
/// types: the uniqueness rule must treat it as shared by design.
/// </summary>
internal static class SecondCallerGuardErrors
{
    internal static Result<UserIdentifierType> RequireCaller(ICurrentUserService currentUserService) =>
        currentUserService.RequireUserId("CallerMissing");
}

/// <summary>Builds the same invariant code directly, so it collides with <see cref="TicketInvariants"/>.</summary>
internal static class SubjectErrors
{
    internal static Error Empty() => Error.Invariant("Tickets.Subject.Empty", "Subject must not be blank");
}
