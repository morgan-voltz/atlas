using Atlas.Domain.Common;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Veille;

/// <summary>
/// Amorce les VeillePacks du <see cref="VeilleCatalog"/> (F-042, idempotent). À exécuter après
/// <see cref="FeedSourceSeeder"/> : les packs référencent les <see cref="FeedSource"/> par URL.
/// Upsert par code : création en version 1, ou mise à jour des sources + montée de version si le
/// catalogue déclare une version supérieure (déclenche le signal de re-synchronisation côté abonnés).
/// </summary>
/// <remarks>
/// Ne modifie <b>jamais</b> un pack non système. Depuis l'espace de noms des packs utilisateurs
/// (<see cref="VeillePack.UserCodePrefix"/>), un utilisateur ne peut plus créer de pack au code d'un pack du
/// catalogue ; mais un pack utilisateur créé avant cette règle peut encore occuper un tel code. Le seeder journalise
/// alors une erreur et passe au pack suivant : le pack système n'est pas créé (renommer son code dans
/// <see cref="VeilleCatalog"/>) et le pack de l'utilisateur reste intact.
/// </remarks>
internal static class VeillePackSeeder
{
    public static Task SeedAsync(IServiceProvider services, CancellationToken ct = default) =>
        SeedAsync(services, VeilleCatalog.Packs, ct);

    /// <summary>Amorce <paramref name="catalog"/> (le <see cref="VeilleCatalog"/> en production, un catalogue de test sinon).</summary>
    internal static async Task SeedAsync(
        IServiceProvider services,
        IReadOnlyList<VeilleCatalog.CatalogPack> catalog,
        CancellationToken ct = default)
    {
        IVeillePackRepository packRepository = services.GetRequiredService<IVeillePackRepository>();
        IFeedSourceRepository sourceRepository = services.GetRequiredService<IFeedSourceRepository>();
        IUnitOfWork unitOfWork = services.GetRequiredService<IUnitOfWork>();
        IDateTimeProvider clock = services.GetRequiredService<IDateTimeProvider>();
        ILogger logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(VeillePackSeeder));

        bool changed = false;

        foreach (VeilleCatalog.CatalogPack definition in catalog)
        {
            IReadOnlyList<FeedSourceId> sourceIds = await ResolveSourceIdsAsync(sourceRepository, definition.SourceUrls, ct);
            if (sourceIds.Count == 0)
            {
                continue;
            }

            VeillePack? existing = await packRepository.GetByCodeAsync(definition.Code, ct);
            if (existing is null)
            {
                Result<VeillePack> created = VeillePack.Create(definition.Code, definition.Name, definition.Description, clock.UtcNow);
                if (created.IsFailure)
                {
                    if (logger.IsEnabled(LogLevel.Error))
                    {
                        logger.LogError(
                            "Catalogue de veille : le pack système « {Code} » est invalide ({ErrorCode} : {Reason}) — non créé.",
                            definition.Code,
                            created.Error!.Code,
                            created.Error.Message);
                    }

                    continue;
                }

                VeillePack pack = created.Value!;
                pack.SetSources(sourceIds);
                await packRepository.AddAsync(pack, ct);
                changed = true;
            }
            else if (!existing.IsSystemPack)
            {
                if (logger.IsEnabled(LogLevel.Error))
                {
                    logger.LogError(
                        "Catalogue de veille : le code « {Code} » est déjà porté par un pack non système (pack {PackId}, "
                        + "visibilité {Visibility}). Pack système non créé ni mis à jour, pack existant laissé intact : "
                        + "renommer le pack dans VeilleCatalog.",
                        definition.Code,
                        existing.Id.Value,
                        existing.Visibility);
                }
            }
            else if (definition.Version > existing.Version)
            {
                while (existing.Version < definition.Version)
                {
                    existing.BumpVersion();
                }

                existing.SetSources(sourceIds);
                packRepository.Update(existing);
                changed = true;
            }
        }

        if (changed)
        {
            await unitOfWork.SaveChangesAsync(ct);
        }
    }

    private static async Task<IReadOnlyList<FeedSourceId>> ResolveSourceIdsAsync(
        IFeedSourceRepository sourceRepository,
        IEnumerable<string> urls,
        CancellationToken ct)
    {
        var ids = new List<FeedSourceId>();
        foreach (string url in urls)
        {
            string canonical = Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? uri.ToString() : url;
            FeedSource? source = await sourceRepository.GetByUrlAsync(canonical, ct);
            if (source is not null)
            {
                ids.Add(source.Id);
            }
        }

        return ids;
    }
}
