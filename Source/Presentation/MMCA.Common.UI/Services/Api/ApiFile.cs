namespace MMCA.Common.UI.Services.Api;

/// <summary>
/// A file an API endpoint returned, read whole by <see cref="ApiFileFetcher"/>.
/// </summary>
/// <param name="Content">The response body.</param>
/// <param name="FileName">
/// The file name the response's <c>Content-Disposition</c> header carries (<c>filename*</c> preferred over
/// <c>filename</c>, surrounding quotes removed), or <see langword="null"/> when it names none. The
/// server's value, so sanitize it before using it as a path.
/// </param>
/// <param name="ContentType">
/// The media type of the response's <c>Content-Type</c> header (for example <c>text/csv</c>), or
/// <see langword="null"/> when it carries none.
/// </param>
#pragma warning disable CA1819 // The bytes are handed straight to a saver or share sheet, which take an array; a copy per read would only add allocation.
public sealed record ApiFile(byte[] Content, string? FileName, string? ContentType);
#pragma warning restore CA1819
