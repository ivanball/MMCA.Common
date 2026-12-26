using System.Globalization;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Infrastructure.Persistence.AuditTrail;

namespace MMCA.Common.Infrastructure.Tests.Persistence.AuditTrail.Owned;

/// <summary>
/// The name of an owned item's trail row, <c>Lines[42].Quantity</c>, tells which item changed. The key
/// in it is the item's own, complete once the database has assigned it, cut when the column has no room
/// for it, and left out when it would show a value the trail redacts. Every row is read back from SQLite.
/// </summary>
public sealed class AuditTrailOwnedItemNameTests : IDisposable
{
    /// <summary>An owner key no item key in these tests equals.</summary>
    private const int BasketId = 9001;

    private const int PropertyNameLength = 128;

    private readonly BasketContext _context = BasketContext.Create(AuditTrailTestHarness.CreateTimeProvider());

    public void Dispose() => _context.Dispose();

    [Fact]
    public async Task TwoItemsEditedInOneSave_AreNamedByTheirOwnKeys()
    {
        var first = new BasketLine { Sku = "A-1", Quantity = 1 };
        var second = new BasketLine { Sku = "B-2", Quantity = 1 };
        await SaveNewBasketAsync(b => b.Lines.AddRange([first, second]));

        first.Quantity = 5;
        second.Quantity = 7;
        var rows = await SaveAndReadAsync();

        var keys = await LineKeysAsync();
        rows.Select(r => (r.PropertyName, r.NewValue)).Should().BeEquivalentTo(new (string?, string?)[]
        {
            (LineColumn(keys["A-1"], "Quantity"), "5"),
            (LineColumn(keys["B-2"], "Quantity"), "7"),
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddedItems_AreNamedByTheKeysTheDatabaseAssigned(bool asynchronous)
    {
        var basket = await SaveNewBasketAsync(b => b.Lines.Add(new BasketLine { Sku = "A-1", Quantity = 1 }));

        basket.Lines.AddRange([new BasketLine { Sku = "B-2", Quantity = 2 }, new BasketLine { Sku = "C-3", Quantity = 3 }]);
        var rows = await SaveAndReadAsync(asynchronous);

        var keys = await LineKeysAsync();
        rows.Select(r => (r.PropertyName, r.NewValue)).Should().BeEquivalentTo(new (string?, string?)[]
        {
            (LineColumn(keys["B-2"], "Sku"), "B-2"),
            (LineColumn(keys["B-2"], "Quantity"), "2"),
            (LineColumn(keys["C-3"], "Sku"), "C-3"),
            (LineColumn(keys["C-3"], "Quantity"), "3"),
        });
    }

    [Fact]
    public async Task RemovedItem_IsNamedByItsKey()
    {
        var basket = await SaveNewBasketAsync(b => b.Lines.AddRange(
            [new BasketLine { Sku = "A-1", Quantity = 1 }, new BasketLine { Sku = "B-2", Quantity = 2 }]));
        var keys = await LineKeysAsync();

        basket.Lines.RemoveAt(1);
        var rows = await SaveAndReadAsync();

        rows.Select(r => (r.PropertyName, r.OldValue)).Should().BeEquivalentTo(new (string?, string?)[]
        {
            (LineColumn(keys["B-2"], "Sku"), "B-2"),
            (LineColumn(keys["B-2"], "Quantity"), "2"),
        });
    }

    [Fact]
    public async Task KeyLongerThanTheRoomLeft_IsCut_AndTheColumnNameStaysWhole()
    {
        var code = new string('k', PropertyNameLength * 2);
        var tag = new BasketTag { Code = code, Note = "before" };
        await SaveNewBasketAsync(b => b.Tags.Add(tag));

        tag.Note = "after";
        var name = (await SaveAndReadAsync()).Should().ContainSingle().Which.PropertyName;

        const string prefix = "Tags[";
        const string suffix = "].Note";
        name.Should().Be(string.Concat(prefix, code.AsSpan(0, PropertyNameLength - prefix.Length - suffix.Length), suffix));
        name.Should().HaveLength(PropertyNameLength);
    }

    [Fact]
    public async Task AssignedKeyUnderAPersonalDataNavigation_IsNowhereInTheRows()
    {
        const string email = "jane.roe@example.com";
        var recipient = new BasketRecipient { Email = email, Note = "added" };

        var names = await AddEditAndRemoveAsync(
            b => b.Recipients.Add(recipient), () => recipient.Note = "edited", b => b.Recipients.Clear(), email);

        names.Should().BeEquivalentTo("Recipients.Email", "Recipients.Note");
    }

    [Fact]
    public async Task RedactedKey_IsNowhereInTheRows()
    {
        const string token = "plain-voucher-token";
        var voucher = new BasketVoucher { Token = token, Note = "added" };

        var names = await AddEditAndRemoveAsync(
            b => b.Vouchers.Add(voucher), () => voucher.Note = "edited", b => b.Vouchers.Clear(), token);

        names.Should().BeEquivalentTo("Vouchers.Token", "Vouchers.Note");
    }

    [Fact]
    public async Task GeneratedKeyUnderAPersonalDataNavigation_IsShown()
    {
        var contact = new BasketContact { Phone = "555-0100" };
        await SaveNewBasketAsync(b => b.Contacts.Add(contact));

        contact.Phone = "555-0199";
        var row = (await SaveAndReadAsync()).Should().ContainSingle().Which;

        var key = await _context.Baskets.AsNoTracking().SelectMany(b => b.Contacts)
            .Select(c => EF.Property<int>(c, "ContactId"))
            .SingleAsync(TestContext.Current.CancellationToken);
        row.PropertyName.Should().Be(
            string.Create(CultureInfo.InvariantCulture, $"Contacts[{key}].Phone"), "a generated number is not personal data");
    }

    private static string LineColumn(int key, string column) =>
        string.Create(CultureInfo.InvariantCulture, $"Lines[{key}].{column}");

    /// <summary>
    /// Adds an item to a saved basket, edits it and removes it, one save each, and asserts each save left
    /// rows and none of them holds <paramref name="hidden"/> in any column.
    /// </summary>
    /// <returns>The distinct names of the rows.</returns>
    private async Task<IReadOnlyList<string?>> AddEditAndRemoveAsync(
        Action<Basket> add, Action edit, Action<Basket> remove, string hidden)
    {
        var basket = await SaveNewBasketAsync(static _ => { });
        List<AuditTrailEntry> rows = [];
        foreach (var change in new Action[] { () => add(basket), edit, () => remove(basket) })
        {
            change();
            var saved = await SaveAndReadAsync();
            saved.Should().NotBeEmpty("the change itself is recorded");
            rows.AddRange(saved);
        }

        rows.SelectMany(r => new[] { r.EntityType, r.EntityKey, r.PropertyName, r.OldValue, r.NewValue })
            .Should().NotContain(text => text != null && text.Contains(hidden, StringComparison.OrdinalIgnoreCase));
        return [.. rows.Select(r => r.PropertyName).Distinct(StringComparer.Ordinal)];
    }

    private async Task<Basket> SaveNewBasketAsync(Action<Basket> fill)
    {
        var basket = new Basket { Id = BasketId, Name = "Basket" };
        fill(basket);
        _context.Baskets.Add(basket);
        await _context.SaveChangesAsync(userId: 1, TestContext.Current.CancellationToken);
        return basket;
    }

    /// <summary>Saves, then reads the rows of owned items this save wrote.</summary>
    private async Task<List<AuditTrailEntry>> SaveAndReadAsync(bool asynchronous = true)
    {
        var before = await _context.TrailRows.AsNoTracking().Select(r => r.Id).ToListAsync(TestContext.Current.CancellationToken);
        if (asynchronous)
        {
            await _context.SaveChangesAsync(userId: 2, TestContext.Current.CancellationToken);
        }
        else
        {
            SaveSynchronously();
        }

        var rows = await _context.TrailRows.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken);
        return [.. rows.Where(r => !before.Contains(r.Id) && r.PropertyName?.Contains('.', StringComparison.Ordinal) == true)];
    }

    private void SaveSynchronously() => _context.SaveChanges(userId: 2);

    /// <summary>The stored key of each line, by its stock keeping unit.</summary>
    private Task<Dictionary<string, int>> LineKeysAsync() =>
        _context.Baskets.AsNoTracking().SelectMany(b => b.Lines)
            .Select(l => new { l.Sku, Key = EF.Property<int>(l, "LineId") })
            .ToDictionaryAsync(l => l.Sku, l => l.Key, StringComparer.Ordinal, TestContext.Current.CancellationToken);
}
