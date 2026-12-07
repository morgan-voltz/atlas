using Atlas.Application.Common.Services;
using Atlas.Application.Companies.Diffusion;
using Atlas.Domain.Common;
using Atlas.Domain.Favorites;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Atlas.Application.Veille.MatchFavoritesInFeedItems;

internal sealed class MatchFavoritesInFeedItemsHandler(
    ICompanyFavoriteRepository favorites,
    IFeedItemFavoriteMatchRepository matches,
    IDateTimeProvider clock,
    PerUserSaver userSaver,
    ILogger<MatchFavoritesInFeedItemsHandler> logger,
    DiffusionPolicy policy)
    : IRequestHandler<MatchFavoritesInFeedItemsCommand, Result<FavoriteMatchSummary>>
{
    /// <summary>Nom minimal pour être considéré comme un signal de matching exploitable.</summary>
    private const int MinNameLength = 3;

    /// <summary>Étape (du job <c>feed-polling</c>) nommée dans la journalisation d'un compte ignoré.</summary>
    private const string Operation = "favorite-matching";

    public async Task<Result<FavoriteMatchSummary>> Handle(
        MatchFavoritesInFeedItemsCommand request,
        CancellationToken cancellationToken)
    {
        // Doc 04 §12.5 : une mention ne survit pas au nom validé qui l'a produite (entreprise devenue restreinte,
        // non réévaluable, favori retiré) — elle conserve ce nom et lie l'article au SIREN. Toutes les 30 minutes.
        int purged = await matches.RemoveWithoutValidatedNameAsync(cancellationToken);
        if (purged > 0 && logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Favoris/Veille : {Purged} mention(s) sans nom validé supprimée(s).", purged);
        }

        IReadOnlyList<CompanyFavorite> all = await favorites.GetAllAsync(cancellationToken);

        // Groupes par user : un user → ses favoris avec un nom validé exploitable (jamais celui d'un SIREN de la liste
        // d'opposition locale, défense en profondeur de la retenue appliquée au démarrage).
        var byUser = all
            .Select(f => (Favorite: f, Name: policy.ValidatedName(f)?.Trim()))
            .Where(f => f.Name is { Length: >= MinNameLength })
            .GroupBy(f => f.Favorite.UserId)
            .ToList();

        int usersScanned = 0;
        int itemsScanned = 0;
        int matchesCreated = 0;
        int usersSkipped = 0;

        foreach (IGrouping<UserId, (CompanyFavorite Favorite, string? Name)> group in byUser)
        {
            cancellationToken.ThrowIfCancellationRequested();

            UserId userId = group.Key;
            var userFavorites = group.ToList();

            IReadOnlyList<FeedItem> candidates =
                await matches.GetCandidatesForUserAsync(userId, request.LookbackDays, cancellationToken);
            if (candidates.Count == 0)
            {
                continue;
            }

            usersScanned++;
            itemsScanned += candidates.Count;

            DateTimeOffset now = clock.UtcNow;
            var newMatches = new List<FeedItemFavoriteMatch>();

            foreach (FeedItem item in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();

                foreach ((CompanyFavorite favorite, string? validatedName) in userFavorites)
                {
                    string name = validatedName!;
                    if (MentionsName(item.Title, item.Summary, name))
                    {
                        newMatches.Add(FeedItemFavoriteMatch.Create(
                            item.Id,
                            userId,
                            favorite.Siren,
                            name,
                            now));
                    }
                }
            }

            if (newMatches.Count == 0)
            {
                continue;
            }

            // Enregistrement par utilisateur : un compte supprimé pendant le matching voit ses mentions abandonnées
            // sans empêcher d'enregistrer celles des autres comptes.
            await matches.AddRangeAsync(newMatches, cancellationToken);
            if (await userSaver.TrySaveAsync(userId, Operation, cancellationToken))
            {
                matchesCreated += newMatches.Count;
            }
            else
            {
                usersSkipped++;
            }
        }

        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug(
                "Favoris/Veille : {Users} user(s), {Items} item(s) scannés, {Matches} mention(s) créée(s), "
                + "{Skipped} user(s) ignoré(s).",
                usersScanned,
                itemsScanned,
                matchesCreated,
                usersSkipped);
        }

        return Result<FavoriteMatchSummary>.Ok(
            new FavoriteMatchSummary(usersScanned, itemsScanned, matchesCreated, usersSkipped));
    }

    /// <summary>
    /// Le titre ou le résumé contient-il le nom de l'entreprise comme mot entier (case-insensitive) ?
    /// Algorithme MVP : <c>Contains</c> normalisé avec frontières « non-lettre » de chaque côté pour limiter
    /// les faux positifs (ex. « Total » ne matche pas « TotalEnergies »).
    /// </summary>
    private static bool MentionsName(string title, string? summary, string name)
    {
        string needle = name.Trim();
        if (needle.Length < MinNameLength)
        {
            return false;
        }

        return ContainsWord(title, needle) || (summary is not null && ContainsWord(summary, needle));
    }

    private static bool ContainsWord(string haystack, string needle)
    {
        int index = haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        while (index >= 0)
        {
            bool startOk = index == 0 || !char.IsLetterOrDigit(haystack[index - 1]);
            int end = index + needle.Length;
            bool endOk = end >= haystack.Length || !char.IsLetterOrDigit(haystack[end]);

            if (startOk && endOk)
            {
                return true;
            }

            index = haystack.IndexOf(needle, index + 1, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }
}
