namespace MMCA.Common.Testing.UI.Theming;

/// <summary>
/// The outcome of <see cref="MudPaletteVariableTestsBase.FindUndefinedPaletteReferences"/>.
/// </summary>
/// <param name="StylesheetsScanned">How many stylesheets the scan read.</param>
/// <param name="UndefinedReferences">Every reference to a variable outside the defined set, in scan order.</param>
public sealed record MudPaletteScanResult(int StylesheetsScanned, IReadOnlyList<MudPaletteReference> UndefinedReferences);
