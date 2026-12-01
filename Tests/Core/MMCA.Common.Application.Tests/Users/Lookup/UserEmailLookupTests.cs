using AwesomeAssertions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Users;
using MMCA.Common.Domain.Auth.Credentials;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.ValueObjects.Contact;
using Moq;

namespace MMCA.Common.Application.Tests.Users.Lookup;

/// <summary>
/// The one find-the-account-by-address read the identity workflows share (<see cref="UserEmailLookup"/>):
/// the predicate matches the stored address exactly and nothing for a null address, and the read is
/// untracked with the soft-delete filter left on, which is what every app's own lookup used to spell out.
/// The EF translation of the predicate is pinned against a real database in the Infrastructure tests
/// (<c>UserEmailLookupTranslationTests</c>).
/// </summary>
public sealed class UserEmailLookupTests
{
    private static readonly Email Ada = Email.Create("ada@example.com").Value!;
    private static readonly Email Grace = Email.Create("grace@example.com").Value!;

    [Fact]
    public void HasEmail_MatchesTheAccountHoldingTheAddressOnly()
    {
        var predicate = UserEmailLookup.HasEmail<LookupUser>(Email.Create(" Ada@Example.COM ").Value).Compile();

        predicate(new LookupUser { Id = 1, Email = Ada }).Should().BeTrue("the value object normalizes the address on creation");
        predicate(new LookupUser { Id = 2, Email = Grace }).Should().BeFalse();
    }

    [Fact]
    public void HasEmail_ForANullAddress_MatchesNoAccount()
    {
        var predicate = UserEmailLookup.HasEmail<LookupUser>(null).Compile();

        predicate(new LookupUser { Id = 1, Email = Ada }).Should().BeFalse();
    }

    [Fact]
    public async Task FindUntrackedByEmailAsync_ReadsUntrackedWithTheSoftDeleteFilterOn()
    {
        var unitOfWork = new Mock<IUnitOfWork>();
        var lookup = UserLookupStub.Wire<LookupUser>(unitOfWork.Object);
        var account = new LookupUser { Id = 3, Email = Ada };
        lookup.Found = account;

        var found = await unitOfWork.Object
            .GetReadRepository<LookupUser, UserIdentifierType>()
            .FindUntrackedByEmailAsync(Ada, TestContext.Current.CancellationToken);

        found.Should().BeSameAs(account);
        lookup.LookupCount.Should().Be(1);
        lookup.LastAsTracking.Should().BeFalse("the workflows re-fetch the account tracked by id before changing it");
        lookup.LastIgnoreQueryFilters.Should().BeFalse("an erased or deleted account is never found by its old address");
        lookup.LastPredicateMatches(account).Should().BeTrue();
        lookup.LastPredicateMatches(new LookupUser { Id = 2, Email = Grace }).Should().BeFalse();
    }

    /// <summary>The smallest account the lookup can find. Public because Moq proxies a repository over it.</summary>
    public sealed class LookupUser : AuditableAggregateRootEntity<UserIdentifierType>, IEmailIdentifiedUser
    {
        /// <inheritdoc />
        public Email Email { get; set; } = default!;
    }
}
