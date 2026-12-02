using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MMCA.Common.Infrastructure.Persistence.Conversions;
using MMCA.Common.Shared.ValueObjects.Contact;
using MMCA.Common.Shared.ValueObjects.Financial;

namespace MMCA.Common.Infrastructure.Persistence.Configuration;

/// <summary>
/// Extension members for <see cref="EntityTypeBuilder{TEntity}"/> used from entity type
/// configurations.
/// </summary>
public static class EntityTypeBuilderExtensions
{
    /// <summary>
    /// The redundant leading word two <see cref="Address"/> property names already carry, dropped
    /// before a column prefix is applied.
    /// </summary>
    private const string AddressPropertyPrefix = "Address";

    /// <summary>
    /// Read-leg fallback for the Currency value converter: the "no currency" sentinel that
    /// <see cref="Money.Zero()"/> carries, whose Code is the empty string. That sentinel is internal
    /// to MMCA.Common.Shared, so a zero Money is the only public handle on it.
    /// </summary>
    private static readonly Currency NoCurrency = Money.Zero().Currency;

    extension<TOwner>(EntityTypeBuilder<TOwner> builder)
        where TOwner : class
    {
        /// <summary>
        /// Maps a <see cref="Money"/> property as an owned type flattened into two columns on the
        /// owner's table: the decimal amount and the ISO 4217 currency code.
        /// <code>
        /// builder.OwnsMoney(p => p.Total, "TotalAmount", "TotalCurrency", required: false);
        /// </code>
        /// <para>
        /// <b>Round-trip contract:</b> every value the WRITE leg can produce materializes back into
        /// a non-null Currency. That includes the EMPTY code a zero <see cref="Money"/> persists: an
        /// aggregate can seed a zero total (<see cref="Money.Zero()"/>, whose Code is the empty
        /// string) and leave it there, so the write leg genuinely persists a code that
        /// <see cref="Currency.FromCode"/> rejects, and the read leg maps it back onto that "no
        /// currency" sentinel. A NON-EMPTY code outside <c>Currency.All</c> is a value the write leg
        /// cannot produce (written outside EF, or a currency removed after rows were written): it
        /// throws <see cref="InvalidOperationException"/> naming the code, the verdict the JSON
        /// converter already gives, instead of turning a foreign-currency amount into a
        /// currency-less one.
        /// </para>
        /// <para>
        /// <b>Precision:</b> the amount is <c>decimal(18,2)</c> on every engine. That is the SQL
        /// Server default made explicit, so PostgreSQL (an unbounded <c>numeric</c> otherwise) and
        /// SQLite store and round amounts the way SQL Server does.
        /// </para>
        /// </summary>
        /// <param name="navigationExpression">The <see cref="Money"/> navigation to map.</param>
        /// <param name="amountColumnName">Column name for <see cref="Money.Amount"/>.</param>
        /// <param name="currencyColumnName">Column name for the ISO 4217 code of <see cref="Money.Currency"/>.</param>
        /// <param name="required">
        /// Whether the navigation itself is required. <see langword="true"/> (the default) matches a
        /// price that must always be present; pass <see langword="false"/> for a total the owner can
        /// leave unset. This is the only facet that differs across the existing call sites, so it is
        /// the only one parameterized beyond the two column names.
        /// </param>
        /// <returns>The same builder instance for chaining.</returns>
        public EntityTypeBuilder<TOwner> OwnsMoney(
            Expression<Func<TOwner, Money?>> navigationExpression,
            string amountColumnName,
            string currencyColumnName,
            bool required = true)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(navigationExpression);
            ArgumentException.ThrowIfNullOrWhiteSpace(amountColumnName);
            ArgumentException.ThrowIfNullOrWhiteSpace(currencyColumnName);

            builder.OwnsOne(navigationExpression, moneyBuilder =>
            {
                moneyBuilder.Property(m => m.Amount)
                    .HasColumnName(amountColumnName)
                    .HasPrecision(18, 2)
                    .IsRequired();

                moneyBuilder.Property(m => m.Currency)
                    .HasConversion(
                        currency => currency.Code,
                        code => string.IsNullOrEmpty(code)
                            ? NoCurrency
                            : Currency.FromCode(code).Value ?? UnknownStoredValue.Throw<Currency>(code))
                    .HasMaxLength(3)
                    .IsUnicode(false)
                    .HasColumnName(currencyColumnName)
                    .IsRequired();
            });

            builder.Navigation(navigationExpression).IsRequired(required);

            return builder;
        }

        /// <summary>
        /// Maps an <see cref="Address"/> property as an owned type flattened into six columns on the
        /// owner's table, using the column names, lengths and required-ness the framework's own
        /// consumers already configure by hand.
        /// <code>
        /// builder.OwnsAddress(p => p.Address);                              // AddressLine1, AddressLine2, AddressCity, ...
        /// builder.OwnsAddress(p => p.ShippingAddress, "ShippingAddress");   // ShippingAddressLine1, ShippingAddressCity, ...
        /// </code>
        /// <para>
        /// <b>Column naming.</b> Each column is the prefix followed by the property name, with the
        /// redundant leading word dropped from the two properties that already carry it: with the
        /// default <c>"Address"</c> prefix that yields <c>AddressLine1</c> and <c>AddressLine2</c>
        /// rather than <c>AddressAddressLine1</c>, and <c>AddressCity</c>, <c>AddressState</c>,
        /// <c>AddressZipCode</c>, <c>AddressCountry</c> for the rest. That is exactly the mapping
        /// the existing hand-written configurations declare, so adopting this helper changes no column
        /// name, length or required-ness.
        /// </para>
        /// <para>
        /// <b>Fixed facets.</b> Max lengths come from <see cref="AddressInvariants"/> (the same
        /// constants the value object validates against, so a column can never be shorter than what
        /// the domain accepts), and every column keeps the provider's Unicode default
        /// (<c>nvarchar</c> on SQL Server): <see cref="Address"/> accepts free text in any script, so
        /// a non-Unicode column would silently replace characters outside the database code page.
        /// Only <see cref="Address.AddressLine1"/> is required, matching the value object, whose other
        /// five fields are optional to support international address formats.
        /// </para>
        /// </summary>
        /// <param name="navigationExpression">The <see cref="Address"/> navigation to map.</param>
        /// <param name="columnPrefix">
        /// The prefix for the six column names. Defaults to <c>"Address"</c>, which reproduces the
        /// existing mapping; pass a different prefix for a second address on the same owner.
        /// </param>
        /// <param name="required">
        /// Whether the navigation itself is required. <see langword="false"/> (the default) matches
        /// the existing call sites, where an owner may have no address at all.
        /// </param>
        /// <returns>The same builder instance for chaining.</returns>
        public EntityTypeBuilder<TOwner> OwnsAddress(
            Expression<Func<TOwner, Address?>> navigationExpression,
            string columnPrefix = "Address",
            bool required = false)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(navigationExpression);
            ArgumentException.ThrowIfNullOrWhiteSpace(columnPrefix);

            builder.OwnsOne(navigationExpression, addressBuilder =>
            {
                addressBuilder.Property(a => a.AddressLine1)
                    .HasColumnName(AddressColumn(columnPrefix, nameof(Address.AddressLine1)))
                    .HasMaxLength(AddressInvariants.AddressLine1MaxLength)
                    .IsRequired();

                addressBuilder.Property(a => a.AddressLine2)
                    .HasColumnName(AddressColumn(columnPrefix, nameof(Address.AddressLine2)))
                    .HasMaxLength(AddressInvariants.AddressLine2MaxLength);

                addressBuilder.Property(a => a.City)
                    .HasColumnName(AddressColumn(columnPrefix, nameof(Address.City)))
                    .HasMaxLength(AddressInvariants.CityMaxLength);

                addressBuilder.Property(a => a.State)
                    .HasColumnName(AddressColumn(columnPrefix, nameof(Address.State)))
                    .HasMaxLength(AddressInvariants.StateMaxLength);

                addressBuilder.Property(a => a.ZipCode)
                    .HasColumnName(AddressColumn(columnPrefix, nameof(Address.ZipCode)))
                    .HasMaxLength(AddressInvariants.ZipCodeMaxLength);

                addressBuilder.Property(a => a.Country)
                    .HasColumnName(AddressColumn(columnPrefix, nameof(Address.Country)))
                    .HasMaxLength(AddressInvariants.CountryMaxLength);
            });

            builder.Navigation(navigationExpression).IsRequired(required);

            return builder;
        }
    }

    /// <summary>
    /// Joins a column prefix to an address property name without doubling the word "Address": the
    /// two line properties are already named <c>AddressLine1</c>/<c>AddressLine2</c>, so the leading
    /// word is dropped from the property name before the prefix is applied. The default
    /// <c>"Address"</c> prefix therefore yields <c>AddressLine1</c> (not
    /// <c>AddressAddressLine1</c>) and <c>AddressCity</c>, and a <c>"ShippingAddress"</c> prefix
    /// yields <c>ShippingAddressLine1</c> and <c>ShippingAddressCity</c>.
    /// </summary>
    /// <param name="columnPrefix">The configured prefix.</param>
    /// <param name="propertyName">The <see cref="Address"/> property name.</param>
    /// <returns>The column name.</returns>
    private static string AddressColumn(string columnPrefix, string propertyName)
        => columnPrefix + (propertyName.StartsWith(AddressPropertyPrefix, StringComparison.Ordinal)
            ? propertyName[AddressPropertyPrefix.Length..]
            : propertyName);
}
