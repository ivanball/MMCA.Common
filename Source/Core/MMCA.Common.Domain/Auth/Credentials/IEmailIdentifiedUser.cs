using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Domain.Auth.Credentials;

/// <summary>
/// The address an account signs in with, exposed to the shared identity workflows so the framework
/// can find the account behind an address itself. Password sign-in
/// (<c>AuthenticationServiceBase</c>), forgot password, email confirmation and both sign-in-link
/// workflows look the account up through this one member, so an app maps the column once and writes
/// no lookup of its own.
/// </summary>
/// <remarks>
/// Implement it with the aggregate's own mapped <see cref="Email"/> property (an implicit
/// implementation, not an explicit one): the lookup is an EF-translated predicate on this member, and
/// EF binds it to the column by the property name. <see cref="Email.Create(string)"/> stores the address
/// trimmed and lower-cased, so the comparison is exact.
/// </remarks>
public interface IEmailIdentifiedUser
{
    /// <summary>Gets the address the account signs in with, unique among the live accounts.</summary>
    Email Email { get; }
}
