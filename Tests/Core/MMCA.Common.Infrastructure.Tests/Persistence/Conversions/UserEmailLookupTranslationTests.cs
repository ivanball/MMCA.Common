using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Application.Users;
using MMCA.Common.Domain.Auth.Credentials;
using MMCA.Common.Infrastructure.Persistence.Conversions;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Conversions;

/// <summary>
/// The database half of the framework's find-the-account-by-address read (<see cref="UserEmailLookup"/>).
/// Its predicate is written once, against <see cref="IEmailIdentifiedUser.Email"/> on a generic account
/// type, rather than against each app's concrete <c>User</c>; these tests prove EF binds that interface
/// member to the entity's own mapped column (stored through <see cref="EmailValueConverter"/>) and
/// translates the comparison, on a real SQLite database and in the SQL Server query.
/// </summary>
public sealed class UserEmailLookupTranslationTests : IDisposable
{
    private readonly AccountContext _sqlite = AccountContext.CreateSqlite();

    public UserEmailLookupTranslationTests()
    {
        _sqlite.Accounts.AddRange(
            new Account { Id = 1, Email = Email.Create("ada@example.com").Value! },
            new Account { Id = 2, Email = Email.Create("grace@example.org").Value! });
        _sqlite.SaveChanges();
        _sqlite.ChangeTracker.Clear();
    }

    public void Dispose() => _sqlite.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Sqlite_FindsTheAccountHoldingTheNormalizedAddress()
    {
        var email = Email.Create(" Ada@Example.COM ").Value;

        var found = await _sqlite.Accounts.AsNoTracking().FirstOrDefaultAsync(UserEmailLookup.HasEmail<Account>(email), Ct);

        found.Should().NotBeNull();
        found!.Id.Should().Be(1);
    }

    [Fact]
    public async Task Sqlite_AnUnknownOrNullAddressFindsNothing()
    {
        var unknown = await _sqlite.Accounts.FirstOrDefaultAsync(
            UserEmailLookup.HasEmail<Account>(Email.Create("alan@example.org").Value), Ct);
        var none = await _sqlite.Accounts.FirstOrDefaultAsync(UserEmailLookup.HasEmail<Account>(null), Ct);

        unknown.Should().BeNull();
        none.Should().BeNull();
    }

    [Fact]
    public void SqlServer_TranslatesToAnEqualityOnTheStoredColumn()
    {
        using var context = AccountContext.CreateSqlServer();

        var sql = context.Accounts
            .Where(UserEmailLookup.HasEmail<Account>(Email.Create("ada@example.com").Value))
            .ToQueryString();

        sql.Should().Contain("[a].[Email] = ");
    }

    /// <summary>An account mapped the way an app's <c>User</c> maps its address.</summary>
    public sealed class Account : IEmailIdentifiedUser
    {
        public int Id { get; set; }

        /// <inheritdoc />
        public Email Email { get; set; } = default!;
    }

    /// <summary>A plain context mapping the value object exactly as the converter's usage note says.</summary>
    private sealed class AccountContext(DbContextOptions<AccountContext> options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();

        public static AccountContext CreateSqlite()
        {
            var context = new AccountContext(new DbContextOptionsBuilder<AccountContext>().UseSqlite("DataSource=:memory:").Options);
            context.Database.OpenConnection();
            context.Database.EnsureCreated();
            return context;
        }

        public static AccountContext CreateSqlServer() =>
            new(new DbContextOptionsBuilder<AccountContext>().UseSqlServer("Server=unused;Database=unused;").Options);

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Account>(entity =>
            {
                entity.HasKey(a => a.Id);
                entity.Property(a => a.Id).ValueGeneratedNever();
                entity.Property(a => a.Email).HasConversion(new EmailValueConverter()).HasMaxLength(EmailInvariants.MaxLength);
            });
    }
}
