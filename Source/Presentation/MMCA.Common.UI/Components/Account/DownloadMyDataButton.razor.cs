using System.Globalization;
using Microsoft.AspNetCore.Components;

namespace MMCA.Common.UI.Components.Account;

/// <summary>
/// Downloads everything the app holds about the signed-in user, from <c>GET users/{id}/export</c>, under
/// the file name the server suggests.
/// </summary>
public partial class DownloadMyDataButton
{
    /// <summary>The signed-in user whose data is exported.</summary>
    [Parameter]
    [EditorRequired]
    public UserIdentifierType UserId { get; set; }

    private string ExportPath => string.Create(CultureInfo.InvariantCulture, $"users/{UserId}/export");

    private string FallbackFileName => string.Create(CultureInfo.InvariantCulture, $"user-data-{UserId}.json");
}
