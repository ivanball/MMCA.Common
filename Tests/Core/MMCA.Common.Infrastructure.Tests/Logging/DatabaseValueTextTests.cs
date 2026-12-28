using AwesomeAssertions;
using MMCA.Common.Logging;

namespace MMCA.Common.Infrastructure.Tests.Logging;

/// <summary>
/// The phrases SQL Server and PostgreSQL put a stored value behind. The value goes, up to the end of
/// its line; the sentence around it, with the table, the index and the column, stays.
/// </summary>
public sealed class DatabaseValueTextTests
{
    public static TheoryData<string, string> Phrases { get; } = new()
    {
        // SQL Server 2601, 2627 and 1505.
        { SaveFailures.Duplicate, SaveFailures.DuplicateWithheld },
        {
            "Violation of UNIQUE KEY constraint 'UX_Users_Email'. Cannot insert duplicate key in object 'dbo.Users'. The duplicate key value is (ada@example.invalid, 7).",
            "Violation of UNIQUE KEY constraint 'UX_Users_Email'. Cannot insert duplicate key in object 'dbo.Users'. The duplicate key value is (withheld)"
        },

        // SQL Server 2628.
        {
            "String or binary data would be truncated in table 'shop.dbo.Users', column 'Email'. Truncated value: 'ada@exam'.",
            "String or binary data would be truncated in table 'shop.dbo.Users', column 'Email'. Truncated value: (withheld)"
        },

        // PostgreSQL 23505 and 23503, with one column, several, and an expression.
        { "Key (\"Email\")=(ada@example.invalid) already exists.", "Key (\"Email\")=(withheld)" },
        { "Key (tenant_id, email)=(7, ada@example.invalid) already exists.", "Key (tenant_id, email)=(withheld)" },
        { "Key (lower(email::text))=(ada@example.invalid) already exists.", "Key (lower(email::text))=(withheld)" },

        // PostgreSQL 23502 and 23514.
        { "Failing row contains (7, ada@example.invalid, null).", "Failing row contains (withheld)" },

        // PostgreSQL 22P02.
        { "invalid input syntax for type integer: \"ada@example.invalid\"", "invalid input syntax for type integer: (withheld)" },
        {
            "invalid input syntax for type timestamp with time zone: \"ada@example.invalid\"",
            "invalid input syntax for type timestamp with time zone: (withheld)"
        },
    };

    public static TheoryData<string?> Unrelated { get; } = new()
    {
        (string?)null,
        string.Empty,
        "Cannot insert duplicate key row in object 'dbo.Users' with unique index 'IX_Users_Email'.",
        "The INSERT statement conflicted with the FOREIGN KEY constraint 'FK_Orders_Users'.",
        "duplicate key value violates unique constraint \"UX_Users_Email\"",
        "The database operation was expected to affect 1 row(s), but actually affected 0 row(s).",
        "Key (email) was looked up.",
        "Conversion failed when converting date and/or time from character string.",
    };

    [Theory]
    [MemberData(nameof(Phrases))]
    public void Withhold_ReplacesTheValue_AndKeepsTheSentence(string text, string expected)
    {
        DatabaseValueText.NamesValue(text).Should().BeTrue();
        DatabaseValueText.Withhold(text).Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(Phrases))]
    public void Withhold_IgnoresTheCaseOfThePhrase(string text, string expected)
    {
        DatabaseValueText.NamesValue(text.ToUpperInvariant()).Should().BeTrue();
        DatabaseValueText.Withhold(text.ToUpperInvariant()).Should().BeEquivalentTo(expected, "only the case differs");
    }

    [Theory]
    [InlineData("nvarchar", "ada@example.invalid", "int")]
    [InlineData("varchar", "", "int")]
    [InlineData("varchar", "O'Hara", "uniqueidentifier")]
    [InlineData("nvarchar", "x' to data type ada@example.invalid", "int")]
    public void Withhold_OfAFailedConversion_KeepsBothTypes(string from, string value, string to)
    {
        var text = $"Conversion failed when converting the {from} value '{value}' to data type {to}.";

        DatabaseValueText.NamesValue(text).Should().BeTrue();
        var withheld = DatabaseValueText.Withhold(text);

        withheld.Should().StartWith($"Conversion failed when converting the {from} value ")
            .And.Contain("(withheld)")
            .And.EndWith($"to data type {to}.");
        withheld.Should().NotContain("ada@example.invalid").And.NotContain("Hara");
    }

    [Theory]
    [InlineData("a) and (b")]
    [InlineData("ada@example.invalid). Really (")]
    public void Withhold_OfAValueWithABracketInIt_LeavesNothingOfItBehind(string value)
    {
        DatabaseValueText.Withhold($"{SaveFailures.DuplicateBeforeTheValue}({value}).").Should().Be(SaveFailures.DuplicateWithheld);
        DatabaseValueText.Withhold($"Key (email)=({value}) already exists.").Should().Be("Key (email)=(withheld)");
        DatabaseValueText.Withhold($"Failing row contains ({value}).").Should().Be("Failing row contains (withheld)");
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Withhold_StopsAtTheEndOfTheLine(string lineEnd)
    {
        var text = $"First line.{lineEnd}{SaveFailures.Duplicate}{lineEnd}The statement has been terminated.{lineEnd}   at Shop.Save()";

        DatabaseValueText.Withhold(text).Should().Be(
            $"First line.{lineEnd}{SaveFailures.DuplicateWithheld}{lineEnd}The statement has been terminated.{lineEnd}   at Shop.Save()");
    }

    [Fact]
    public void Withhold_OfTwoPhrasesOnTwoLines_ReplacesBoth() =>
        DatabaseValueText.Withhold($"{SaveFailures.Duplicate}\nKey (email)=(ada@example.invalid) already exists.\n{SaveFailures.Duplicate}")
            .Should().Be($"{SaveFailures.DuplicateWithheld}\nKey (email)=(withheld)\n{SaveFailures.DuplicateWithheld}");

    [Theory]
    [MemberData(nameof(Unrelated))]
    public void ATextWithNoneOfThePhrases_NamesNoValue_AndStaysAsItIs(string? text)
    {
        DatabaseValueText.NamesValue(text).Should().BeFalse();
        if (text is not null)
        {
            DatabaseValueText.Withhold(text).Should().Be(text);
        }
    }
}
