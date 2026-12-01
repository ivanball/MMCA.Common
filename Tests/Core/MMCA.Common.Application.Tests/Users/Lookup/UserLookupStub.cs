using System.Linq.Expressions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Auth.Credentials;
using MMCA.Common.Domain.Entities;
using Moq;

namespace MMCA.Common.Application.Tests.Users.Lookup;

/// <summary>
/// Stands in for the framework's find-by-address read (<c>UserEmailLookup</c>) behind a mocked unit of
/// work: the workflow bases read through <see cref="IUnitOfWork.GetReadRepository{TEntity, TIdentifierType}"/>,
/// so <see cref="UserLookupStub.Wire"/> points that at a repository whose predicate read answers
/// <see cref="Found"/> and records what it was asked.
/// </summary>
/// <typeparam name="TUser">The test user aggregate.</typeparam>
public sealed class UserLookupStub<TUser>
    where TUser : AuditableAggregateRootEntity<UserIdentifierType>, IEmailIdentifiedUser
{
    internal UserLookupStub()
    {
    }

    /// <summary>The account the read answers, or <see langword="null"/> for an unknown address.</summary>
    public TUser? Found { get; set; }

    /// <summary>How many times the workflow read an account by address.</summary>
    public int LookupCount { get; private set; }

    /// <summary>The predicate of the last read, or <see langword="null"/> before the first.</summary>
    public Expression<Func<TUser, bool>>? LastPredicate { get; private set; }

    /// <summary>Whether the last read asked for change tracking.</summary>
    public bool LastAsTracking { get; private set; }

    /// <summary>Whether the last read asked to include soft-deleted rows.</summary>
    public bool LastIgnoreQueryFilters { get; private set; }

    /// <summary>Whether the last read's predicate matches <paramref name="user"/>, evaluated in memory.</summary>
    /// <param name="user">The candidate account.</param>
    /// <returns><see langword="true"/> when it matches.</returns>
    public bool LastPredicateMatches(TUser user) =>
        LastPredicate is not null && LastPredicate.Compile()(user);

    internal Task<TUser?> Answer(Expression<Func<TUser, bool>> where, bool asTracking, bool ignoreQueryFilters)
    {
        LookupCount++;
        LastPredicate = where;
        LastAsTracking = asTracking;
        LastIgnoreQueryFilters = ignoreQueryFilters;
        return Task.FromResult(Found);
    }
}

/// <summary>Creates <see cref="UserLookupStub{TUser}"/> instances wired into a mocked unit of work.</summary>
public static class UserLookupStub
{
    /// <summary>
    /// Points <paramref name="unitOfWork"/> (a Moq object) at a read repository answering
    /// <see cref="UserLookupStub{TUser}.Found"/>, and returns the stub that controls it.
    /// </summary>
    /// <typeparam name="TUser">The test user aggregate.</typeparam>
    /// <param name="unitOfWork">The mocked unit of work the workflow under test was given.</param>
    /// <param name="found">The account the read answers at first.</param>
    /// <returns>The stub.</returns>
    public static UserLookupStub<TUser> Wire<TUser>(IUnitOfWork unitOfWork, TUser? found = null)
        where TUser : AuditableAggregateRootEntity<UserIdentifierType>, IEmailIdentifiedUser
    {
        var stub = new UserLookupStub<TUser> { Found = found };
        var repository = new Mock<IReadRepository<TUser, UserIdentifierType>>();
        repository
            .Setup(r => r.FirstOrDefaultAsync(
                It.IsAny<Expression<Func<TUser, bool>>>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<bool>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Returns((Expression<Func<TUser, bool>> where, IEnumerable<string>? _, bool asTracking, bool ignoreQueryFilters, CancellationToken _) =>
                stub.Answer(where, asTracking, ignoreQueryFilters));

        Mock.Get(unitOfWork)
            .Setup(u => u.GetReadRepository<TUser, UserIdentifierType>())
            .Returns(repository.Object);
        return stub;
    }
}
