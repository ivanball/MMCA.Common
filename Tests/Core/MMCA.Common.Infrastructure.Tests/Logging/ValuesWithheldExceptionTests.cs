using AwesomeAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using MMCA.Common.Logging;
using Npgsql;

namespace MMCA.Common.Infrastructure.Tests.Logging;

/// <summary>
/// The exception that stands in for a logged one whose chain names a stored value: everything that
/// helps to find the fault stays (types, stack traces, index and constraint names), the value does not,
/// whatever the server's language. An exception that names no value is logged as itself.
/// </summary>
public sealed class ValuesWithheldExceptionTests
{
    private const string LinkSeparator = " ---> ";

    [Fact]
    public void For_AnExceptionThatNamesNoValue_IsTheSameInstance()
    {
        var foreignKey = SaveFailures.Caught(547, "The INSERT statement conflicted with the FOREIGN KEY constraint 'FK_Orders_Users'.");
        var aggregate = new AggregateException(new InvalidOperationException("one"), new TimeoutException("two"));
        var postgres = new PostgresException("duplicate key value violates unique constraint \"UX_Users_Email\"", "ERROR", "ERROR", "23505");

        ValuesWithheldException.For(foreignKey).Should().BeSameAs(foreignKey);
        ValuesWithheldException.For(aggregate).Should().BeSameAs(aggregate);
        ValuesWithheldException.For(postgres).Should().BeSameAs(postgres);
    }

    [Fact]
    public void For_AChainThatNamesAValue_IsAStandInWithoutAnInnerException()
    {
        var original = SaveFailures.Caught();

        var standIn = ValuesWithheldException.For(original);

        standIn.Should().BeOfType<ValuesWithheldException>();
        standIn.InnerException.Should().BeNull("a provider that walks the chain would find the value there");
        CapturedLine.TextsOf(standIn).Should().NotContain(text => text.Contains(SaveFailures.Email, StringComparison.Ordinal));
    }

    [Fact]
    public void Message_HasEveryExceptionOfTheChain_WithItsTypeName()
    {
        var original = new InvalidOperationException("The import stopped.", SaveFailures.Caught());

        var links = ValuesWithheldException.For(original).Message.Split(LinkSeparator);

        links.Should().HaveCount(3);
        links[0].Should().EndWith("InvalidOperationException: The import stopped.");
        links[1].Should().EndWith("DbUpdateException: An error occurred while saving the entity changes.");
        links[2].Should().EndWith($"SqlException: {SaveFailures.DuplicateWithheld}");
    }

    [Fact]
    public void ToString_IsTheOriginalText_WithOnlyTheValueReplaced()
    {
        var original = SaveFailures.Caught();
        var expected = original.ToString().Replace($"({SaveFailures.Email}).", "(withheld)", StringComparison.Ordinal);

        var text = ValuesWithheldException.For(original).ToString();

        text.Should().Be(expected);
        text.Should().Contain(typeof(DbUpdateException).FullName!)
            .And.Contain(typeof(SqlException).FullName!)
            .And.Contain(SaveFailures.IndexName)
            .And.Contain(original.StackTrace!);
    }

    [Fact]
    public void StackTrace_IsTheOriginals()
    {
        var original = SaveFailures.Caught();
        original.StackTrace.Should().NotBeNullOrEmpty("the test needs a thrown exception");

        ValuesWithheldException.For(original).StackTrace.Should().Be(original.StackTrace);
    }

    // The texts are the German server's (written without umlauts), so no phrase matches: only the
    // number says that a value is in there.
    [Theory]
    [InlineData(2601, "Eine Zeile mit doppeltem Schluessel kann nicht eingefuegt werden. Der doppelte Schluesselwert ist (ada@example.invalid).")]
    [InlineData(2627, "Verletzung der UNIQUE KEY-Einschraenkung. Der doppelte Schluesselwert ist (ada@example.invalid).")]
    [InlineData(1505, "Die CREATE UNIQUE INDEX-Anweisung wurde beendet. Der doppelte Schluesselwert ist (ada@example.invalid).")]
    [InlineData(2628, "Zeichenfolgen- oder Binaerdaten wuerden abgeschnitten. Abgeschnittener Wert: 'ada@example.invalid'.")]
    [InlineData(245, "Fehler beim Konvertieren des nvarchar-Werts 'ada@example.invalid' in den int-Datentyp.")]
    public void For_ASqlErrorInAnotherLanguage_IsRecognizedByItsNumber(int number, string message)
    {
        var bare = SaveFailures.Caught(SqlExceptionFactory.Create(number, message));
        var wrapped = SaveFailures.Caught(number, message);

        // An aggregate repeats the text of its inner exceptions in its own message.
        var aggregated = SaveFailures.Caught(new AggregateException(new TimeoutException("other"), wrapped, bare));

        foreach (var original in new[] { bare, wrapped, aggregated })
        {
            var standIn = ValuesWithheldException.For(original);

            standIn.Should().BeOfType<ValuesWithheldException>();
            standIn.Message.Should().Contain("SqlException");
            CapturedLine.TextsOf(standIn).Should().NotContain(text => text.Contains(SaveFailures.Email, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void For_ASqlErrorWhoseValueHasALineBreak_WithholdsBothLines(string lineBreak)
    {
        var original = SaveFailures.Caught(2601, $"{SaveFailures.DuplicateBeforeTheValue}(12 Main Street{lineBreak}{SaveFailures.Email}).");

        var texts = CapturedLine.TextsOf(ValuesWithheldException.For(original));

        texts.Should().NotContain(text => text.Contains(SaveFailures.Email, StringComparison.Ordinal))
            .And.NotContain(text => text.Contains("12 Main Street", StringComparison.Ordinal));
        texts.Should().Contain(text => text.Contains(SaveFailures.IndexName, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void For_AnAggregate_LooksAtEveryInnerException(int position)
    {
        List<Exception> inner = [new TimeoutException("first"), new InvalidOperationException("second")];
        inner.Insert(position, SaveFailures.Caught());
        var original = SaveFailures.Caught(new InvalidOperationException("Outer.", new AggregateException("Several failed.", inner)));

        var standIn = ValuesWithheldException.For(original);

        standIn.Should().BeOfType<ValuesWithheldException>();
        standIn.Message.Should().Contain("AggregateException: Several failed.")
            .And.Contain("TimeoutException: first")
            .And.Contain("InvalidOperationException: second")
            .And.Contain($"SqlException: {SaveFailures.DuplicateBeforeTheValue}");
        CapturedLine.TextsOf(standIn).Should().NotContain(text => text.Contains(SaveFailures.Email, StringComparison.Ordinal));
        standIn.ToString().Should().Contain(SaveFailures.IndexName);
    }

    [Fact]
    public void For_APostgresErrorWithItsDetail_WithholdsTheDetail_AndKeepsTheConstraint()
    {
        var postgres = new PostgresException(
            "duplicate key value violates unique constraint \"UX_Users_Email\"",
            "ERROR",
            "ERROR",
            "23505",
            detail: $"Key (\"Email\")=({SaveFailures.Email}) already exists.");
        postgres.ToString().Should().Contain(SaveFailures.Email, "the driver writes the detail, so the test is meaningful");

        var standIn = ValuesWithheldException.For(SaveFailures.Caught(new DbUpdateException("Save failed.", postgres)));

        standIn.Should().BeOfType<ValuesWithheldException>();
        CapturedLine.TextsOf(standIn).Should().NotContain(text => text.Contains(SaveFailures.Email, StringComparison.Ordinal));
        standIn.ToString().Should().Contain("UX_Users_Email").And.Contain(typeof(PostgresException).FullName!);
        standIn.Message.Should().Contain("PostgresException: ").And.Contain("Key (\"Email\")=(withheld)");
    }
}
