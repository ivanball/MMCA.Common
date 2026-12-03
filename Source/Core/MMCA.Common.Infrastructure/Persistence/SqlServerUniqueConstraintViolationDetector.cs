using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;

namespace MMCA.Common.Infrastructure.Persistence;

/// <summary>
/// SQL Server implementation of <see cref="IUniqueConstraintViolationDetector"/>: walks the
/// inner-exception chain and answers from the provider's own error numbers rather than from the
/// wording of a message.
/// <para>
/// EF Core surfaces a rejected insert as a <c>DbUpdateException</c> wrapping the provider's
/// <see cref="SqlException"/>, so the chain is walked rather than the outermost exception alone.
/// The two numbers that matter are 2601 (duplicate key rejected by a unique INDEX) and 2627
/// (duplicate key violating a PRIMARY KEY or UNIQUE constraint); every other SQL Server error (a
/// foreign-key failure, a deadlock victim, a timeout) is deliberately NOT a unique violation by
/// number and must keep propagating, because treating those as a collision would either loop or
/// hide a real fault. The only way such a link still classifies is the message fallback below,
/// which every link (a <see cref="SqlException"/> with another number included) passes through.
/// </para>
/// <para>
/// This is also the default registration for hosts running another engine, so the other engines'
/// own codes are checked before any text: PostgreSQL through the provider-neutral
/// <see cref="DbException.SqlState"/> (<c>23505</c>, unique_violation, which Npgsql's
/// <c>PostgresException</c> reports whatever the server's <c>lc_messages</c> locale), and SQLite
/// through <see cref="SqliteException.SqliteExtendedErrorCode"/> (2067, a UNIQUE constraint, and
/// 1555, a PRIMARY KEY). The message fallback below runs only after those, for a link that carries
/// no code: SQLite reports <c>UNIQUE constraint failed</c> and an English-locale PostgreSQL
/// <c>duplicate key value violates unique constraint</c>, and the fallback recognises both.
/// </para>
/// <para>
/// Stateless by construction: it holds nothing between calls and reads only the exception handed
/// to it, which is what lets the container register it as a singleton.
/// </para>
/// </summary>
public sealed class SqlServerUniqueConstraintViolationDetector : IUniqueConstraintViolationDetector
{
    /// <summary>SQL Server error 2601: duplicate key rejected by a unique INDEX.</summary>
    private const int UniqueIndexViolation = 2601;

    /// <summary>SQL Server error 2627: duplicate key violating a PRIMARY KEY or UNIQUE constraint.</summary>
    private const int UniqueConstraintViolation = 2627;

    /// <summary>The SQLSTATE PostgreSQL reports for a unique or primary-key violation (unique_violation).</summary>
    private const string UniqueViolationSqlState = "23505";

    /// <summary>SQLite extended result code SQLITE_CONSTRAINT_UNIQUE.</summary>
    private const int SqliteConstraintUnique = 2067;

    /// <summary>SQLite extended result code SQLITE_CONSTRAINT_PRIMARYKEY.</summary>
    private const int SqliteConstraintPrimaryKey = 1555;

    /// <summary>The wording SQL Server and PostgreSQL share, matched only by the fallback below.</summary>
    private const string DuplicateKeyText = "duplicate key";

    /// <summary>The wording SQLite uses for the same rejection.</summary>
    private const string UniqueConstraintFailedText = "UNIQUE constraint failed";

    /// <inheritdoc />
    public bool IsUniqueConstraintViolation(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (IsUniqueViolationByCode(current))
            {
                return true;
            }

            // Fallback, and ONLY a fallback: it exists so a link in the chain that is not a
            // SqlException still classifies, though it runs on every link, a SqlException whose
            // number did not match included. A wrapper that captured the provider failure as text
            // (a retry decorator re-throwing its own type, another engine's provider, a test double
            // standing in for the provider) carries the number nowhere but the message, and both
            // 2601 and 2627 report "Cannot insert duplicate key". The numbers themselves are never
            // matched as text: they do not appear in the message, so searching for them would match
            // nothing real while happily matching an unrelated exception that quoted those digits.
            if (current.Message.Contains(DuplicateKeyText, StringComparison.OrdinalIgnoreCase)
                || current.Message.Contains(UniqueConstraintFailedText, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether one link of the chain is a provider exception whose own code (not its wording) names a
    /// unique or primary-key violation: SQL Server's error number, SQLite's extended result code, or
    /// the SQLSTATE any other ADO.NET provider (PostgreSQL) reports.
    /// </summary>
    private static bool IsUniqueViolationByCode(Exception exception) => exception switch
    {
        SqlException sqlException => sqlException.Number is UniqueIndexViolation or UniqueConstraintViolation,
        SqliteException sqliteException => sqliteException.SqliteExtendedErrorCode is SqliteConstraintUnique or SqliteConstraintPrimaryKey,
        DbException dbException => string.Equals(dbException.SqlState, UniqueViolationSqlState, StringComparison.Ordinal),
        _ => false,
    };
}
