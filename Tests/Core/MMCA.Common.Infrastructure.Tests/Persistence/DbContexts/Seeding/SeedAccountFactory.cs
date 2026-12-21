using System.Reflection;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Seeding;

namespace MMCA.Common.Infrastructure.Tests.Persistence.DbContexts.Seeding;

/// <summary>
/// Builds a <see cref="SeedAccount"/> by member name rather than by constructor position, so the
/// tests of an optional password and of the "only when nobody holds this role" mark compile before
/// either exists, and keep compiling whichever shape (positional parameter or init property) the
/// mark takes.
/// </summary>
internal static class SeedAccountFactory
{
    /// <summary>
    /// The assumed name of the mark on <see cref="SeedAccount"/>: a <see langword="bool"/>, default
    /// <see langword="false"/>, that seeds the account only when no account holds its role.
    /// </summary>
    public const string RoleConditionMember = "OnlyWhenRoleUnheld";

    /// <summary>Creates a seed account; a <see langword="null"/> password means "no password".</summary>
    public static SeedAccount Create(string email, string? password, string role, bool onlyWhenRoleUnheld = false)
    {
        var constructor = typeof(SeedAccount).GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .Single(c => c.GetParameters().Any(p => p.Name == nameof(SeedAccount.Email)));
        var parameters = constructor.GetParameters();
        var markIsAParameter = parameters.Any(p => p.Name == RoleConditionMember);

        var arguments = parameters.Select(p => p.Name switch
        {
            nameof(SeedAccount.Email) => email,
            nameof(SeedAccount.Password) => password,
            nameof(SeedAccount.Role) => role,
            RoleConditionMember => onlyWhenRoleUnheld,
            _ when p.HasDefaultValue => p.DefaultValue,
            _ => throw new InvalidOperationException(
                $"SeedAccount has a required parameter '{p.Name}' these tests do not know."),
        }).ToArray();

        var account = (SeedAccount)constructor.Invoke(arguments);
        if (!onlyWhenRoleUnheld || markIsAParameter)
        {
            return account;
        }

        var mark = typeof(SeedAccount).GetProperty(RoleConditionMember, BindingFlags.Public | BindingFlags.Instance);
        if (mark is null || mark.PropertyType != typeof(bool) || !mark.CanWrite)
        {
            throw new InvalidOperationException(
                $"SeedAccount has no settable bool '{RoleConditionMember}' member yet (the \"only when nobody holds this role\" mark).");
        }

        mark.SetValue(account, true);
        return account;
    }
}
