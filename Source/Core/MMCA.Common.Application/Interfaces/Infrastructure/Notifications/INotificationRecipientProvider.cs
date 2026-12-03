namespace MMCA.Common.Application.Interfaces.Infrastructure.Notifications;

/// <summary>
/// Provides the user IDs that should receive a push notification, one page at a time.
/// Consuming apps implement this to resolve recipients based on their domain model
/// (e.g., all users, users in a role, subscribers to a topic).
/// </summary>
/// <remarks>
/// <para>
/// The delivery walk reads the recipients as a keyset: each delivery page asks for the next
/// <c>take</c> ids after the last id it delivered, so no page ever loads the whole audience. An
/// implementation reads the page from its store (<c>WHERE Id &gt; @after ORDER BY Id</c> with a row
/// limit) rather than filtering a full list in memory.
/// </para>
/// <para>
/// <b>The page contract.</b> <see cref="GetRecipientPageAsync"/> returns distinct ids, ascending,
/// every one greater than <c>afterUserId</c>, and EXACTLY <c>take</c> of them unless the walk has
/// reached the end of the audience: the delivery handler reads a shorter page as the last one and
/// completes the notification. An implementation that filters rows after reading them (for example an
/// in-memory exclusion the store cannot express) must keep reading past the filtered rows until the
/// page is full or the store is exhausted, or the walk ends early and silently skips everyone after
/// the thinned page. <see cref="CountRecipientsAsync"/> applies the same filter as the pages.
/// </para>
/// </remarks>
public interface INotificationRecipientProvider
{
    /// <summary>
    /// Gets the next page of recipient user identifiers, in ascending order, after
    /// <paramref name="afterUserId"/> (from the start when <see langword="null"/>).
    /// </summary>
    /// <param name="afterUserId">The last id of the previous page, or <see langword="null"/> for the first page.</param>
    /// <param name="take">The page size; the page holds exactly this many ids unless the walk is at its end.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Distinct ascending ids greater than <paramref name="afterUserId"/>, at most <paramref name="take"/>.</returns>
    Task<IReadOnlyList<UserIdentifierType>> GetRecipientPageAsync(
        UserIdentifierType? afterUserId,
        int take,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts every eligible recipient, with the same filter as <see cref="GetRecipientPageAsync"/>.
    /// Read once per send, for the notification's recipient count and the no-recipients answer.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of distinct eligible recipients.</returns>
    Task<int> CountRecipientsAsync(CancellationToken cancellationToken = default);
}
