using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Infrastructure.Tests.TestDoubles;

namespace MMCA.Common.Infrastructure.Tests.Logging;

/// <summary>The failed saves the log tests write, each naming the same person's address.</summary>
internal static class SaveFailures
{
    /// <summary>The value no log line may hold.</summary>
    public const string Email = "ada@example.invalid";

    /// <summary>The index name every log line of a duplicate keeps.</summary>
    public const string IndexName = "IX_Users_Email";

    /// <summary>SQL Server's text of a duplicate, up to the value.</summary>
    public const string DuplicateBeforeTheValue =
        $"Cannot insert duplicate key row in object 'dbo.Users' with unique index '{IndexName}'. The duplicate key value is ";

    /// <summary>SQL Server's text of a duplicate.</summary>
    public const string Duplicate = $"{DuplicateBeforeTheValue}({Email}).";

    /// <summary>What is left of it in a log.</summary>
    public const string DuplicateWithheld = $"{DuplicateBeforeTheValue}(withheld)";

    /// <summary>A duplicate as EF Core throws it.</summary>
    /// <param name="number">The server's error number.</param>
    /// <param name="message">The server's text.</param>
    /// <returns>The thrown and caught exception, with its stack trace.</returns>
    public static Exception Caught(int number = 2601, string message = Duplicate) =>
        Caught(new DbUpdateException("An error occurred while saving the entity changes.", SqlExceptionFactory.Create(number, message)));

    /// <summary>Throws and catches <paramref name="exception"/>, so it carries a stack trace.</summary>
    /// <param name="exception">The exception.</param>
    /// <returns>The same exception.</returns>
    public static Exception Caught(Exception exception)
    {
        try
        {
            Throw(exception);
        }
        catch (Exception caught)
        {
            return caught;
        }

        throw new InvalidOperationException("Unreachable: Throw always throws.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Throw(Exception exception) => throw exception;
}
