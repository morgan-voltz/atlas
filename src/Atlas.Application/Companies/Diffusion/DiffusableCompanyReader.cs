using Atlas.Domain.Companies;
using Atlas.Domain.Companies.Attachments;
using Atlas.Domain.Inpi;
using Atlas.Shared.Result;
using Microsoft.Extensions.Logging;

namespace Atlas.Application.Companies.Diffusion;

/// <summary>
/// Lecteur applicatif <b>unique</b> des données entreprises (doc 04 §12.5) : seul type de l'Application autorisé à
/// dépendre de <see cref="ICompanyDataProvider"/> (règle vérifiée par les tests d'architecture). Il ne renvoie que des
/// vues produites par <see cref="DiffusionPolicy"/> et applique lui-même les capacités de la vue (pièces,
/// téléchargement), en défense en profondeur des contrôles des handlers.
/// </summary>
/// <remarks>
/// Toute fiche évaluée restreinte est notée dans <see cref="RestrictedSirenObservations"/> (aucune écriture ici : le
/// job nocturne appelle ce lecteur en parallèle) ; ces observations sont appliquées aux données conservées de tous les
/// suiveurs en fin de requête (doc 04 §12.5.4).
/// </remarks>
internal sealed class DiffusableCompanyReader(
    ICompanyDataProvider provider,
    DiffusionPolicy policy,
    RestrictedSirenObservations observations,
    ILogger<DiffusableCompanyReader> logger)
{
    /// <summary>Fiche d'une unité légale, réduite à ce que son niveau de diffusion autorise.</summary>
    public async Task<Result<UniteLegaleDiffusable>> GetAsync(
        Siren siren,
        InpiAccessCredentials credentials,
        CancellationToken ct)
    {
        Result<UniteLegale> company = await provider.GetBySirenAsync(siren, credentials, ct);
        if (company.IsFailure)
        {
            return Result<UniteLegaleDiffusable>.Fail(company.Error!);
        }

        UniteLegaleDiffusable view = policy.Apply(company.Value!);
        if (view.IsRestricted)
        {
            observations.Observe(view.Siren);
        }

        return Result<UniteLegaleDiffusable>.Ok(view);
    }

    /// <summary>
    /// Recherche par nom : les éléments que la politique exclut sont retirés de la page avant tout mapping. Le
    /// nombre total reste celui des éléments renvoyés (sémantique F-005) ; aucun compteur d'exclusion n'est exposé.
    /// </summary>
    public async Task<Result<PagedResult<CompanySummaryDiffusable>>> SearchAsync(
        CompanySearchQuery query,
        InpiAccessCredentials credentials,
        CancellationToken ct)
    {
        Result<PagedResult<CompanySummary>> search = await provider.SearchByNameAsync(query, credentials, ct);
        if (search.IsFailure)
        {
            return Result<PagedResult<CompanySummaryDiffusable>>.Fail(search.Error!);
        }

        PagedResult<CompanySummary> page = search.Value!;
        var listed = new List<CompanySummaryDiffusable>(page.Items.Count);
        int excluded = 0;
        int unknown = 0;
        foreach (CompanySummary summary in page.Items)
        {
            if (summary.StatutDiffusion == StatutDiffusion.Inconnu)
            {
                unknown++;
            }

            if (policy.ApplyToSummary(summary) is { } view)
            {
                listed.Add(view);
            }
            else
            {
                excluded++;
            }
        }

        // Jamais le terme recherché ni un nom : des compteurs seulement.
        if (excluded > 0 && logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug("Recherche par nom : {Excluded} résultat(s) exclu(s) (diffusion restreinte).", excluded);
        }

        if (unknown > 0 && logger.IsEnabled(LogLevel.Warning))
        {
            logger.LogWarning(
                "Recherche par nom : {Unknown} résultat(s) sans statut de diffusion lisible, "
                + "traité(s) comme restreint(s).",
                unknown);
        }

        return Result<PagedResult<CompanySummaryDiffusable>>.Ok(
            new PagedResult<CompanySummaryDiffusable>(listed, page.Page, page.PageSize, listed.Count));
    }

    /// <summary>
    /// Pièces déposées (F-013) : refusées en <see cref="CompanyErrors.DiffusionRestreinte"/> si la vue ne permet pas de
    /// les lister ; libellés remplacés par ceux de la politique (neutres hors fiche complète).
    /// </summary>
    public async Task<Result<IReadOnlyList<CompanyAttachment>>> GetAttachmentsAsync(
        UniteLegaleDiffusable view,
        InpiAccessCredentials credentials,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(view);

        if (!view.CanListDocuments)
        {
            return Result<IReadOnlyList<CompanyAttachment>>.Fail(CompanyErrors.DiffusionRestreinte(view.Siren));
        }

        Result<IReadOnlyList<CompanyAttachment>> attachments =
            await provider.GetAttachmentsAsync(view.Siren, credentials, ct);
        if (attachments.IsFailure)
        {
            return attachments;
        }

        return Result<IReadOnlyList<CompanyAttachment>>.Ok(
            [.. attachments.Value!.Select(attachment =>
                attachment with { Name = DiffusionPolicy.AttachmentLabel(view, attachment) })]);
    }

    /// <summary>
    /// Téléchargement d'une pièce issue de <see cref="GetAttachmentsAsync"/> pour la même vue : refusé en
    /// <see cref="CompanyErrors.DiffusionRestreinte"/>, sans appel INPI, hors fiche complète.
    /// </summary>
    public Task<Result<AttachmentContent>> DownloadAttachmentAsync(
        UniteLegaleDiffusable view,
        CompanyAttachment attachment,
        InpiAccessCredentials credentials,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(view);

        return view.CanDownloadDocuments
            ? provider.DownloadAttachmentAsync(view.Siren, attachment, credentials, ct)
            : Task.FromResult(Result<AttachmentContent>.Fail(CompanyErrors.DiffusionRestreinte(view.Siren)));
    }
}
