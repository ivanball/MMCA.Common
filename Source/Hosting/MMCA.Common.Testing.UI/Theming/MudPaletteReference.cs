using System.Globalization;

namespace MMCA.Common.Testing.UI.Theming;

/// <summary>
/// One undefined <c>var(--mud-palette-...)</c> reference found by
/// <see cref="MudPaletteVariableTestsBase.FindUndefinedPaletteReferences"/>.
/// </summary>
/// <param name="File">The stylesheet, relative to its scan root, with forward slashes.</param>
/// <param name="Line">The 1-based line of the reference.</param>
/// <param name="Variable">The referenced variable name, prefix included.</param>
public sealed record MudPaletteReference(string File, int Line, string Variable)
{
    /// <summary>Formats the reference as <c>path.css:line --mud-palette-name</c>.</summary>
    /// <returns>The formatted reference.</returns>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{File}:{Line} {Variable}");
}
