using System.Globalization;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Administration;

namespace MMCA.Common.UI.Gallery.Pages;

/// <summary>A canned account of the gallery's <c>/admin/users</c> roster.</summary>
internal sealed record GalleryAccount : IUserAdminDTO
{
    /// <inheritdoc />
    public UserIdentifierType Id { get; init; }

    /// <inheritdoc />
    public required string Email { get; init; }

    /// <inheritdoc />
    public required string Role { get; init; }

    /// <inheritdoc />
    public bool IsLocked { get; init; }

    /// <summary>The whole roster as one page, whatever the filters ask for.</summary>
    /// <returns>Three accounts and their count.</returns>
    public static Result<(IReadOnlyList<GalleryAccount> Items, int TotalItems)> Page()
    {
        IReadOnlyList<GalleryAccount> items = [.. Enumerable.Range(1, 3).Select(static i => new GalleryAccount
        {
            Id = i,
            Email = string.Create(CultureInfo.InvariantCulture, $"account{i}@example.com"),
            Role = i == 1 ? "Admin" : "Member",
            IsLocked = i == 3,
        })];
        return Result.Success((items, items.Count));
    }
}
