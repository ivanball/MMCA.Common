using AwesomeAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MMCA.Common.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Npgsql;

namespace MMCA.Common.Infrastructure.Tests.Persistence;

/// <summary>
/// Covers both halves of <see cref="SqlServerUniqueConstraintViolationDetector"/>: the provider
/// error numbers, which are the authoritative answer, and the message fallback that carries the
/// links in the chain that are not a <see cref="SqlException"/>. The number cases build a real
/// <see cref="SqlException"/> through <see cref="SqlExceptionFactory"/>, which FAILS the test when a
/// provider upgrade moves the factory it depends on: the number cases are never skipped.
/// </summary>
public sealed class SqlServerUniqueConstraintViolationDetectorTests
{
    private readonly SqlServerUniqueConstraintViolationDetector _sut = new();

    [Theory]
    [InlineData(2601)]
    [InlineData(2627)]
    public void IsUniqueConstraintViolation_WithAUniqueViolationNumber_ReturnsTrue(int number)
    {
        var exception = SqlExceptionFactory.Create(number, "Cannot insert duplicate key row in object 'dbo.Widgets'.");

        _sut.IsUniqueConstraintViolation(exception).Should().BeTrue();
    }

    [Fact]
    public void IsUniqueConstraintViolation_WithAUniqueViolationNumberWrappedByEfCore_ReturnsTrue()
    {
        // The shape EF Core produces: DbUpdateException wrapping the provider's own error. The
        // message on the wrapper says nothing about a duplicate, so only the number can answer.
        var inner = SqlExceptionFactory.Create(2627, "Violation of UNIQUE KEY constraint 'UX_Widgets_Code'.");

        var exception = new InvalidOperationException("An error occurred while saving the entity changes.", inner);

        _sut.IsUniqueConstraintViolation(exception).Should().BeTrue();
    }

    [Fact]
    public void IsUniqueConstraintViolation_WithAnUnrelatedSqlErrorNumber_ReturnsFalse()
    {
        // 547 is the foreign-key violation: a real fault that must keep propagating.
        var exception = SqlExceptionFactory.Create(
            547,
            "The INSERT statement conflicted with the FOREIGN KEY constraint 'FK_Widgets_Owners'.");

        _sut.IsUniqueConstraintViolation(exception).Should().BeFalse();
    }

    [Fact]
    public void IsUniqueConstraintViolation_WithDuplicateKeyOnTheOuterException_ReturnsTrue()
    {
        var exception = new InvalidOperationException(
            "Cannot insert duplicate key row in object 'dbo.Widgets'.");

        _sut.IsUniqueConstraintViolation(exception).Should().BeTrue();
    }

    [Fact]
    public void IsUniqueConstraintViolation_WithDuplicateKeyDeepInTheChain_ReturnsTrue()
    {
        var exception = new InvalidOperationException(
            "Outer",
            new InvalidOperationException(
                "Middle",
                new InvalidOperationException("Cannot insert duplicate key.")));

        _sut.IsUniqueConstraintViolation(exception).Should().BeTrue();
    }

    [Fact]
    public void IsUniqueConstraintViolation_IgnoresCasing_ReturnsTrue() =>
        _sut.IsUniqueConstraintViolation(new InvalidOperationException("Cannot insert DUPLICATE KEY row."))
            .Should().BeTrue();

    [Fact]
    public void IsUniqueConstraintViolation_WithTheSqliteWording_ReturnsTrue() =>
        _sut.IsUniqueConstraintViolation(
            new InvalidOperationException("SQLite Error 19: 'UNIQUE constraint failed: Widgets.Code'."))
            .Should().BeTrue();

    [Fact]
    public void IsUniqueConstraintViolation_WithAnUnrelatedFailure_ReturnsFalse()
    {
        var exception = new InvalidOperationException(
            "An error occurred while saving the entity changes.",
            new InvalidOperationException(
                "The INSERT statement conflicted with the FOREIGN KEY constraint 'FK_Widgets_Owners'."));

        _sut.IsUniqueConstraintViolation(exception).Should().BeFalse();
    }

    [Fact]
    public void IsUniqueConstraintViolation_WithAMessageMerelyQuotingTheErrorNumbers_ReturnsFalse()
    {
        // The numbers are never matched as text: they appear only in SqlException.Number, so a
        // message that happens to contain those digits must not be mistaken for a collision.
        var exception = new InvalidOperationException(
            "Command timed out after 2601 milliseconds (correlation 2627).");

        _sut.IsUniqueConstraintViolation(exception).Should().BeFalse();
    }

    // PER-3: the other engines' own codes answer before any text, so a localized message still classifies.
    [Fact]
    public void IsUniqueConstraintViolation_WithPostgresUniqueViolationSqlState_AndALocalizedMessage_ReturnsTrue()
    {
        // A German-locale server: the text matches neither fallback literal, only the SQLSTATE can answer.
        var inner = new PostgresException(
            "doppelter Schluesselwert verletzt Unique-Constraint \"UX_Widgets_Code\"", "FEHLER", "ERROR", "23505");

        var exception = new InvalidOperationException("An error occurred while saving the entity changes.", inner);

        _sut.IsUniqueConstraintViolation(exception).Should().BeTrue();
    }

    [Fact]
    public void IsUniqueConstraintViolation_WithAnotherPostgresSqlState_ReturnsFalse()
    {
        // 23503 is foreign_key_violation: a real fault that must keep propagating.
        var exception = new PostgresException(
            "Einfuegen oder Aktualisieren verletzt Fremdschluessel-Constraint", "FEHLER", "ERROR", "23503");

        _sut.IsUniqueConstraintViolation(exception).Should().BeFalse();
    }

    [Theory]
    [InlineData("CREATE TABLE Widgets (Id INTEGER PRIMARY KEY, Code TEXT NOT NULL UNIQUE)", "INSERT INTO Widgets (Id, Code) VALUES (2, 'a')")]
    [InlineData("CREATE TABLE Widgets (Id INTEGER NOT NULL, Code TEXT NOT NULL, CONSTRAINT PK_Widgets PRIMARY KEY (Id, Code))", "INSERT INTO Widgets (Id, Code) VALUES (1, 'a')")]
    public void IsUniqueConstraintViolation_WithARealSqliteConstraintFailure_ReturnsTrueByExtendedCode(string createTable, string duplicateInsert)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        Execute(connection, createTable);
        Execute(connection, "INSERT INTO Widgets (Id, Code) VALUES (1, 'a')");

        var exception = Assert.Throws<SqliteException>(() => Execute(connection, duplicateInsert));

        exception.SqliteExtendedErrorCode.Should().BeOneOf(2067, 1555);
        _sut.IsUniqueConstraintViolation(exception).Should().BeTrue();
    }

    [Fact]
    public void IsUniqueConstraintViolation_WithASqliteUniqueExtendedCode_AndNoMatchingText_ReturnsTrue()
    {
        var exception = new SqliteException("contrainte non respectee", 19, 2067);

        _sut.IsUniqueConstraintViolation(exception).Should().BeTrue();
    }

    [Fact]
    public void IsUniqueConstraintViolation_WithASqliteNotNullConstraint_ReturnsFalse()
    {
        // 1299 is SQLITE_CONSTRAINT_NOTNULL: same primary code 19, not a collision.
        var exception = new SqliteException("NOT NULL constraint failed: Widgets.Code", 19, 1299);

        _sut.IsUniqueConstraintViolation(exception).Should().BeFalse();
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
