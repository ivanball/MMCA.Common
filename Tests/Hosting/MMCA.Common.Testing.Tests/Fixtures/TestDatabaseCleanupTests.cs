using System.Reflection;
using AwesomeAssertions;
using Microsoft.Data.SqlClient;
using MMCA.Common.Testing.Fixtures;
using Xunit;

namespace MMCA.Common.Testing.Tests.Fixtures;

/// <summary>
/// Dropping the throwaway databases of a fixture: a drop SQL Server picks as a deadlock victim is tried
/// again, and one database that stays does not keep the others. Emptying one between tests: a reset that
/// meets a background write is tried again, and any other failure is not.
/// </summary>
public sealed class TestDatabaseCleanupTests
{
    private const int DeadlockVictim = 1205;
    private const int CannotDrop = 3702;
    private const int ConstraintConflict = 547;
    private const int InvalidObjectName = 208;

    private readonly List<string> _attempts = [];
    private readonly List<TimeSpan> _waits = [];

    [Fact]
    public async Task ADeadlockVictim_IsTriedAgain_AndTheDatabaseIsGone()
    {
        var failures = new Queue<Exception>([SqlError(DeadlockVictim), SqlError(DeadlockVictim)]);

        await DropAsync(["one"], _ => failures.TryDequeue(out var failure) ? failure : null);

        _attempts.Should().Equal("one", "one", "one");
        _waits.Should().HaveCount(2).And.BeInAscendingOrder().And.OnlyHaveUniqueItems("each wait is longer than the one before");
        _waits.Max().Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ADeadlockEveryTime_IsTriedFiveTimes_ThenReported()
    {
        var act = () => DropAsync(["one"], _ => SqlError(DeadlockVictim));

        (await act.Should().ThrowAsync<AggregateException>()).And.InnerExceptions.Should().ContainSingle()
            .Which.Should().BeOfType<SqlException>().Which.Number.Should().Be(DeadlockVictim);
        _attempts.Should().HaveCount(5);
    }

    [Fact]
    public async Task ADatabaseThatCannotBeDropped_DoesNotKeepTheOthers_AndIsReportedByName()
    {
        var act = () => DropAsync(["one", "two", "three"], name => name == "two" ? SqlError(CannotDrop) : null);

        var reported = await act.Should().ThrowAsync<AggregateException>();
        reported.And.Message.Should().Contain("two").And.NotContain("one").And.NotContain("three");
        reported.And.InnerExceptions.Should().ContainSingle();
        _attempts.Should().Equal(["one", "two", "three"], "only a deadlock is worth another try");
        _waits.Should().BeEmpty();
    }

    [Theory]
    [InlineData(ConstraintConflict)]
    [InlineData(DeadlockVictim)]
    public async Task AResetThatMeetsABackgroundWrite_IsTriedAgain(int error)
    {
        var failures = new Queue<Exception>([SqlError(error), SqlError(error)]);

        await ResetAsync(() => failures.TryDequeue(out var failure) ? failure : null);

        _attempts.Should().HaveCount(3);
        _waits.Should().HaveCount(2).And.BeInAscendingOrder();
    }

    [Fact]
    public async Task AResetThatFailsEveryTime_IsTriedFiveTimes_ThenThrowsTheFailure()
    {
        var act = () => ResetAsync(() => SqlError(ConstraintConflict));

        (await act.Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(ConstraintConflict);
        _attempts.Should().HaveCount(5);
    }

    [Fact]
    public async Task AResetThatFailsForAnotherReason_IsNotTriedAgain()
    {
        var act = () => ResetAsync(() => SqlError(InvalidObjectName));

        (await act.Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(InvalidObjectName);
        _attempts.Should().ContainSingle();
        _waits.Should().BeEmpty();
    }

    [Fact]
    public async Task ADropRefusedByAConstraint_IsNotTriedAgain()
    {
        var act = () => DropAsync(["one"], _ => SqlError(ConstraintConflict));

        await act.Should().ThrowAsync<AggregateException>();
        _attempts.Should().ContainSingle("only a reset can meet a background write");
    }

    private Task ResetAsync(Func<Exception?> failureOf) =>
        TestDatabaseCleanup.ResetAsync(
            () =>
            {
                _attempts.Add("reset");
                return failureOf() is { } failure ? Task.FromException(failure) : Task.CompletedTask;
            },
            wait =>
            {
                _waits.Add(wait);
                return Task.CompletedTask;
            });

    private Task DropAsync(string[] names, Func<string, Exception?> failureOf) =>
        TestDatabaseCleanup.DropAllAsync(
            names,
            name =>
            {
                _attempts.Add(name);
                return failureOf(name) is { } failure ? Task.FromException(failure) : Task.CompletedTask;
            },
            wait =>
            {
                _waits.Add(wait);
                return Task.CompletedTask;
            });

    /// <summary>A genuine <see cref="SqlException"/>, which has no public constructor.</summary>
    private static SqlException SqlError(int number)
    {
        const BindingFlags nonPublic = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        var constructor = typeof(SqlError).GetConstructors(nonPublic)
            .Where(candidate => candidate.GetParameters() is [{ ParameterType: var first }, ..] && first == typeof(int))
            .OrderBy(candidate => candidate.GetParameters().Length)
            .First();
        object?[] arguments =
        [
            number,
            .. constructor.GetParameters().Skip(1).Select(static object? (parameter) => parameter.ParameterType switch
            {
                var type when type == typeof(string) => "test",
                { IsValueType: true } type => Activator.CreateInstance(type),
                _ => null,
            }),
        ];
        var errors = (SqlErrorCollection)Activator.CreateInstance(typeof(SqlErrorCollection), nonPublic: true)!;
        typeof(SqlErrorCollection).GetMethod("Add", nonPublic, [typeof(SqlError)])!.Invoke(errors, [constructor.Invoke(arguments)]);

        return (SqlException)typeof(SqlException)
            .GetMethod("CreateException", nonPublic, [typeof(SqlErrorCollection), typeof(string)])!
            .Invoke(null, [errors, "16.0.0"])!;
    }
}
