using System.Globalization;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Auth.Administration;
using MMCA.Common.Application.Auth.TwoFactor;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Mail;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Tests.Users;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.Tests.Auth.Administration.TwoFactorRemoval;

/// <summary>A user with an address, a stored language and one role.</summary>
public sealed class RemovalTestUser : TestIdentityUser
{
    public string Role { get; set; } = "Member";
}

/// <summary>The smallest app-side subclass: only the role is the app's to say.</summary>
public class TestTwoFactorRemovalService(
    IUnitOfWork unitOfWork,
    ITwoFactorStore twoFactorStore,
    IUserSessionsAdministrationService sessions,
    IAuditTrailWriter auditTrail,
    UserAdministrationRules rules,
    IEmailSender emailSender,
    ILogger logger)
    : TwoFactorRemovalServiceBase<RemovalTestUser>(
        unitOfWork, twoFactorStore, sessions, auditTrail, rules, emailSender, logger)
{
    protected override string GetRole(RemovalTestUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return user.Role;
    }
}

/// <summary>An app that writes its own email, and shows which language it was asked for.</summary>
public sealed class OwnEmailTwoFactorRemovalService(
    IUnitOfWork unitOfWork,
    ITwoFactorStore twoFactorStore,
    IUserSessionsAdministrationService sessions,
    IAuditTrailWriter auditTrail,
    UserAdministrationRules rules,
    IEmailSender emailSender,
    ILogger logger)
    : TestTwoFactorRemovalService(
        unitOfWork, twoFactorStore, sessions, auditTrail, rules, emailSender, logger)
{
    protected override string ComposeSubject() => "subject-" + CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;

    protected override string ComposeBody() => "<p>body-" + CultureInfo.CurrentUICulture.TwoLetterISOLanguageName + "</p>";
}

/// <summary>
/// A unit of work whose transaction behaves as the contract of
/// <see cref="IUnitOfWork.ExecuteInTransactionAsync{TResult}"/> says: what was done inside it lasts only
/// when the operation returned no failure, and an exception or a failed result undoes it. What a double does outside a transaction
/// lasts at once, so a step left out of the transaction shows as an effect that was not undone.
/// </summary>
internal sealed class LedgerUnitOfWork(IRepository<RemovalTestUser, UserIdentifierType> users) : IUnitOfWork
{
    private readonly List<string> _staged = [];
    private readonly List<string> _lasting = [];

    /// <summary>The effects that lasted, in the order they were made.</summary>
    public IReadOnlyList<string> Lasting => _lasting;

    /// <summary>How many transactions were asked for.</summary>
    public int Transactions { get; private set; }

    public bool InTransaction { get; private set; }

    /// <summary>Runs the operation once more after undoing the first run, as a retrying execution strategy does.</summary>
    public bool RetriesOnce { get; set; }

    /// <summary>When set, the commit throws it.</summary>
    public Exception? CommitFailure { get; set; }

    public void Record(string effect) => (InTransaction ? _staged : _lasting).Add(effect);

    public IRepository<TEntity, TIdentifierType> GetRepository<TEntity, TIdentifierType>()
        where TEntity : AuditableAggregateRootEntity<TIdentifierType>
        where TIdentifierType : notnull =>
        (IRepository<TEntity, TIdentifierType>)users;

    public IReadRepository<TEntity, TIdentifierType> GetReadRepository<TEntity, TIdentifierType>()
        where TEntity : AuditableBaseEntity<TIdentifierType>
        where TIdentifierType : notnull =>
        (IReadRepository<TEntity, TIdentifierType>)users;

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);

    public void RequestExplicitKeyInsert()
    {
    }

    public async Task<TResult> ExecuteInTransactionAsync<TResult>(
        Func<CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        Transactions++;
        InTransaction = true;
        try
        {
            if (RetriesOnce)
            {
                await operation(cancellationToken);
                _staged.Clear();
            }

            var result = await operation(cancellationToken);
            if (CommitFailure is not null)
            {
                throw CommitFailure;
            }

            if (result is not Result { IsFailure: true })
            {
                _lasting.AddRange(_staged);
            }

            return result;
        }
        finally
        {
            _staged.Clear();
            InTransaction = false;
        }
    }

    public void Dispose()
    {
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>One log line with everything a sink could write of it.</summary>
internal sealed record LoggedLine(LogLevel Level, string Everything, IReadOnlyList<object?> Values);

/// <summary>Keeps every log line: its message, its values and its exception.</summary>
internal sealed class LineLogger : ILogger
{
    private readonly List<LoggedLine> _lines = [];

    public IReadOnlyList<LoggedLine> Lines => _lines;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        ArgumentNullException.ThrowIfNull(formatter);

        List<object?> values = state is IEnumerable<KeyValuePair<string, object?>> pairs ? [.. pairs.Select(pair => pair.Value)] : [];
        var everything = string.Join('\n', values.Append(formatter(state, exception)).Append(exception?.ToString()));
        _lines.Add(new LoggedLine(logLevel, everything, values));
    }
}
