using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MMCA.Common.Shared.ValueObjects;

namespace MMCA.Common.Infrastructure.Persistence.Conversions;

/// <summary>
/// EF Core value converter that stores an <see cref="Enumeration{TEnumeration}"/> member as its
/// <see cref="Enumeration{TEnumeration}.Value"/> and rebuilds the member on read. Mapping through
/// <c>HasConversion</c> rather than <c>OwnsOne</c> keeps the backing column a plain
/// <see langword="int"/> column, so replacing a CLR enum property with a smart enumeration is not a
/// schema change.
/// <para>
/// <b>Usage:</b> apply to an enumeration property in an entity configuration:
/// <code>
/// builder.Property(p => p.Priority)
///     .HasConversion(new EnumerationValueConverter&lt;Priority&gt;())
///     .IsRequired();
/// </code>
/// Column facets (requiredness, default value, precision) deliberately stay at the call site: they
/// differ per entity and are not the converter's business. The same converter serves an OPTIONAL
/// property: EF never passes a null to a converter that does not convert nulls, so a NULL column
/// stays a <see langword="null"/> member and the reverse. Map one through the non-generic overload,
/// <c>.HasConversion((ValueConverter)new EnumerationValueConverter&lt;Priority&gt;()).IsRequired(false)</c>,
/// because the generic overload compares the converter's non-nullable model type with the
/// property's nullable one.
/// </para>
/// <para>
/// <b>Read-leg contract:</b> a stored value no member declares THROWS
/// <see cref="InvalidOperationException"/> naming the value (through
/// <see cref="UnknownStoredValue"/>, since an expression tree cannot hold a <see langword="throw"/>), the
/// same verdict the JSON converter gives. Every value the write leg can produce round-trips, because
/// the write leg can only persist an already-declared member; only a value written outside EF (a
/// manual script, a data fix, a member deleted from the enumeration after rows were written) fails,
/// and it fails at the read instead of as a <see langword="null"/> member far from it.
/// </para>
/// </summary>
/// <typeparam name="TEnumeration">The concrete enumeration type being mapped.</typeparam>
public sealed class EnumerationValueConverter<TEnumeration> : ValueConverter<TEnumeration, int>
    where TEnumeration : Enumeration<TEnumeration>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="EnumerationValueConverter{TEnumeration}"/> class.
    /// </summary>
    public EnumerationValueConverter()
        : base(
            member => member.Value,
            value => Enumeration<TEnumeration>.FromValue(value).Value ?? UnknownStoredValue.Throw<TEnumeration>(value))
    {
    }
}

/// <summary>
/// EF Core value converter that stores an <see cref="Enumeration{TEnumeration}"/> member as its
/// <see cref="Enumeration{TEnumeration}.Name"/> and rebuilds the member on read. It keeps a column
/// that already holds names (a CLR enum mapped with <c>HasConversion&lt;string&gt;()</c>) a text
/// column with the same stored values, so replacing that enum with a smart enumeration is neither a
/// column type change nor a data rewrite. Use <see cref="EnumerationValueConverter{TEnumeration}"/>
/// for an <see langword="int"/> column.
/// <para>
/// <b>Usage:</b>
/// <code>
/// builder.Property(t => t.Status)
///     .HasConversion(new EnumerationNameValueConverter&lt;TicketStatus&gt;())
///     .HasMaxLength(32)
///     .IsRequired();
/// </code>
/// </para>
/// <para>
/// <b>Read-leg contract:</b> the same as <see cref="EnumerationValueConverter{TEnumeration}"/>'s.
/// <see cref="Enumeration{TEnumeration}.FromName"/> matches case-insensitively, and a NON-EMPTY name
/// no member declares throws <see cref="InvalidOperationException"/> naming it. Empty text (which
/// no member declares and the write leg never writes) still materializes a <see langword="null"/>
/// member: only a non-empty unknown value is a verdict about the data.
/// </para>
/// </summary>
/// <typeparam name="TEnumeration">The concrete enumeration type being mapped.</typeparam>
public sealed class EnumerationNameValueConverter<TEnumeration> : ValueConverter<TEnumeration, string>
    where TEnumeration : Enumeration<TEnumeration>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="EnumerationNameValueConverter{TEnumeration}"/> class.
    /// </summary>
    public EnumerationNameValueConverter()
        : base(
            member => member.Name,
            text => string.IsNullOrEmpty(text)
                ? null!
                : Enumeration<TEnumeration>.FromName(text).Value ?? UnknownStoredValue.Throw<TEnumeration>(text))
    {
    }
}
