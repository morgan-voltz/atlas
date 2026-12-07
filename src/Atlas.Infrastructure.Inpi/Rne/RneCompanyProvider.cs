using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Atlas.Domain.Companies;
using Atlas.Domain.Companies.Attachments;
using Atlas.Domain.Inpi;
using Atlas.Infrastructure.Inpi.Authentication;
using Atlas.Infrastructure.Inpi.Common;
using Atlas.Shared.Result;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;

namespace Atlas.Infrastructure.Inpi.Rne;

/// <summary>
/// Lecture entreprise via le RNE (fiche par SIREN, recherche par dénomination, actes &amp; bilans).
/// Le token Bearer est mis en cache par compte INPI (<see cref="InpiTokenCache"/>, partagé avec le test de
/// connexion) jusqu'à peu avant son expiration ; en cas de 401, on ré-authentifie une fois. Actes et bilans
/// se listent par une route commune (<see cref="RneAttachmentMapper"/>) mais se téléchargent par des routes
/// distinctes (<see cref="DownloadRoute(AttachmentType, string)"/>). Toute défaillance de transport — y compris un
/// rejet du pipeline de résilience (délai dépassé, circuit ouvert) — devient <see cref="InpiErrors.Unavailable"/>,
/// jamais une exception ; de même pour une réponse 2xx inexploitable (corps illisible — vide, HTML, JSON tronqué,
/// chaîne non décodable — ou hors contrat), journalisée sans son contenu (<see cref="InpiResponseReader"/>). Les
/// corps sont lus sous des bornes de taille et de durée (<see cref="InpiOptions"/>, docs/17 §17) : JSON lus en entier,
/// pièces PDF remises en flux après vérification de leur signature.
/// </summary>
internal sealed class RneCompanyProvider(
    HttpClient httpClient,
    IInpiAuthenticationProvider authenticationProvider,
    InpiTokenCache tokenCache,
    IOptions<InpiOptions> options,
    ILogger<RneCompanyProvider> logger) : ICompanyDataProvider
{
    // Opérations journalisées : routes RNE sans aucune valeur (ni SIREN, ni terme recherché, ni id de pièce).
    private const string GetBySirenOperation = "GET companies/{siren}";
    private const string SearchOperation = "GET companies?companyName={terme}";
    private const string AttachmentsOperation = "GET companies/{siren}/attachments";

    public Task<Result<UniteLegale>> GetBySirenAsync(
        Siren siren,
        InpiAccessCredentials credentials,
        CancellationToken ct = default) =>
        ExecuteAsync(credentials, (token, token2Ct) => TryGetBySirenAsync(siren, token, token2Ct), ct);

    public Task<Result<PagedResult<CompanySummary>>> SearchByNameAsync(
        CompanySearchQuery query,
        InpiAccessCredentials credentials,
        CancellationToken ct = default) =>
        ExecuteAsync(credentials, (token, innerCt) => TrySearchByNameAsync(query, token, innerCt), ct);

    public Task<Result<IReadOnlyList<CompanyAttachment>>> GetAttachmentsAsync(
        Siren siren,
        InpiAccessCredentials credentials,
        CancellationToken ct = default) =>
        ExecuteAsync(credentials, (token, innerCt) => TryGetAttachmentsAsync(siren, token, innerCt), ct);

    public Task<Result<AttachmentContent>> DownloadAttachmentAsync(
        Siren siren,
        CompanyAttachment attachment,
        InpiAccessCredentials credentials,
        CancellationToken ct = default)
    {
        // Garde-fous avant tout appel réseau (défense en profondeur : les handlers applicatifs filtrent déjà) :
        // une pièce non publique n'est jamais demandée à l'INPI, une famille sans route connue non plus.
        if (attachment.IsConfidential)
        {
            return Task.FromResult(Result<AttachmentContent>.Fail(AttachmentErrors.Confidential));
        }

        string? route = DownloadRoute(attachment);
        if (route is null)
        {
            return Task.FromResult(Result<AttachmentContent>.Fail(AttachmentErrors.NotFound));
        }

        return ExecuteAsync(
            credentials,
            (token, innerCt) => TryDownloadAttachmentAsync(siren, attachment, route, token, innerCt),
            ct);
    }

    /// <summary>Obtient un token (caché), exécute la tentative, et réessaie une fois après ré-auth sur 401.</summary>
    private async Task<Result<T>> ExecuteAsync<T>(
        InpiAccessCredentials credentials,
        Func<string, CancellationToken, Task<(Result<T> Result, bool Unauthorized)>> attempt,
        CancellationToken ct)
    {
        Result<string> token = await GetTokenAsync(credentials, forceRefresh: false, ct);
        if (token.IsFailure)
        {
            return Result<T>.Fail(token.Error!);
        }

        (Result<T> result, bool unauthorized) = await attempt(token.Value!, ct);
        if (!unauthorized)
        {
            return result;
        }

        Result<string> refreshed = await GetTokenAsync(credentials, forceRefresh: true, ct);
        if (refreshed.IsFailure)
        {
            return Result<T>.Fail(refreshed.Error!);
        }

        (result, _) = await attempt(refreshed.Value!, ct);
        return result;
    }

    private async Task<(Result<UniteLegale> Result, bool Unauthorized)> TryGetBySirenAsync(
        Siren siren,
        string token,
        CancellationToken ct)
    {
        (HttpResponseMessage? response, bool unauthorized, Error? transportError) =
            await SendAsync(HttpMethod.Get, $"companies/{siren.Value}", token, ct);

        if (response is null)
        {
            return (Result<UniteLegale>.Fail(transportError!), unauthorized);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return (Result<UniteLegale>.Fail(CompanyErrors.NotFound(siren)), false);
            }

            if (!response.IsSuccessStatusCode)
            {
                return (Result<UniteLegale>.Fail(InpiErrors.Unavailable), false);
            }

            (bool readable, JsonElement body) = await InpiResponseReader.TryReadJsonAsync<JsonElement>(
                response, options.Value.JsonReadLimits, logger, GetBySirenOperation, ct);
            if (!readable)
            {
                return (Result<UniteLegale>.Fail(InpiErrors.Unavailable), false);
            }

            if (body.ValueKind != JsonValueKind.Object)
            {
                InpiResponseReader.LogUnexpectedBody(logger, GetBySirenOperation, response, "un objet JSON");
                return (Result<UniteLegale>.Fail(InpiErrors.Unavailable), false);
            }

            (bool mapped, UniteLegale? company) = InpiResponseReader.TryMap(
                response, logger, GetBySirenOperation, () => RneCompanyMapper.Map(siren, body));
            if (!mapped)
            {
                return (Result<UniteLegale>.Fail(InpiErrors.Unavailable), false);
            }

            return (Result<UniteLegale>.Ok(company!), false);
        }
    }

    private async Task<(Result<PagedResult<CompanySummary>> Result, bool Unauthorized)> TrySearchByNameAsync(
        CompanySearchQuery query,
        string token,
        CancellationToken ct)
    {
        string url = $"companies?companyName={Uri.EscapeDataString(query.Term)}&page={query.Page}&pageSize={query.PageSize}";

        (HttpResponseMessage? response, bool unauthorized, Error? transportError) =
            await SendAsync(HttpMethod.Get, url, token, ct);

        if (response is null)
        {
            return (Result<PagedResult<CompanySummary>>.Fail(transportError!), unauthorized);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return (Ok(EmptyPage(query)), false);
            }

            if (!response.IsSuccessStatusCode)
            {
                return (Result<PagedResult<CompanySummary>>.Fail(InpiErrors.Unavailable), false);
            }

            (bool readable, JsonElement body) = await InpiResponseReader.TryReadJsonAsync<JsonElement>(
                response, options.Value.JsonReadLimits, logger, SearchOperation, ct);
            if (!readable)
            {
                return (Result<PagedResult<CompanySummary>>.Fail(InpiErrors.Unavailable), false);
            }

            (bool mapped, List<CompanySummary>? summaries) =
                InpiResponseReader.TryMap(response, logger, SearchOperation, () => MapSummaries(body));
            if (!mapped)
            {
                return (Result<PagedResult<CompanySummary>>.Fail(InpiErrors.Unavailable), false);
            }

            var page = new PagedResult<CompanySummary>(summaries!, query.Page, query.PageSize, summaries!.Count);
            return (Ok(page), false);
        }

        static Result<PagedResult<CompanySummary>> Ok(PagedResult<CompanySummary> value) =>
            Result<PagedResult<CompanySummary>>.Ok(value);
    }

    /// <summary>
    /// Entreprises d'une page de recherche ; les éléments inexploitables (sans SIREN valide) sont écartés, et un JSON
    /// qui n'est pas un tableau donne une page vide (limite connue, cf. F-005).
    /// </summary>
    private static List<CompanySummary> MapSummaries(JsonElement body)
    {
        var summaries = new List<CompanySummary>();
        if (body.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in body.EnumerateArray())
            {
                if (RneCompanyMapper.MapSummary(item) is { } summary)
                {
                    summaries.Add(summary);
                }
            }
        }

        return summaries;
    }

    private static PagedResult<CompanySummary> EmptyPage(CompanySearchQuery query) =>
        new([], query.Page, query.PageSize, 0);

    // ── F-013 : actes & bilans ──────────────────────────────────────────────────────

    private async Task<(Result<IReadOnlyList<CompanyAttachment>> Result, bool Unauthorized)> TryGetAttachmentsAsync(
        Siren siren,
        string token,
        CancellationToken ct)
    {
        (HttpResponseMessage? response, bool unauthorized, Error? transportError) =
            await SendAsync(HttpMethod.Get, $"companies/{siren.Value}/attachments", token, ct);

        if (response is null)
        {
            return (Result<IReadOnlyList<CompanyAttachment>>.Fail(transportError!), unauthorized);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return (Result<IReadOnlyList<CompanyAttachment>>.Ok([]), false);
            }

            // 403 documenté par l'INPI : « l'utilisateur authentifié n'a pas les habilitations nécessaires »
            // (Actes §F, comptes annuels §I) — un problème d'accès réparable par l'utilisateur, pas une panne.
            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                return (Result<IReadOnlyList<CompanyAttachment>>.Fail(InpiErrors.ApiAccessNotAllowed), false);
            }

            if (!response.IsSuccessStatusCode)
            {
                return (Result<IReadOnlyList<CompanyAttachment>>.Fail(InpiErrors.Unavailable), false);
            }

            (bool readable, JsonElement body) = await InpiResponseReader.TryReadJsonAsync<JsonElement>(
                response, options.Value.JsonReadLimits, logger, AttachmentsOperation, ct);
            if (!readable)
            {
                return (Result<IReadOnlyList<CompanyAttachment>>.Fail(InpiErrors.Unavailable), false);
            }

            (bool mapped, List<CompanyAttachment>? attachments) =
                InpiResponseReader.TryMap(response, logger, AttachmentsOperation, () => RneAttachmentMapper.Map(body));
            if (!mapped)
            {
                return (Result<IReadOnlyList<CompanyAttachment>>.Fail(InpiErrors.Unavailable), false);
            }

            // Structure hors contrat documenté → indisponibilité plutôt qu'une liste vide trompeuse.
            if (attachments is null)
            {
                InpiResponseReader.LogUnexpectedBody(
                    logger, AttachmentsOperation, response, "un objet { actes, bilans, bilansSaisis } (tableaux)");
                return (Result<IReadOnlyList<CompanyAttachment>>.Fail(InpiErrors.Unavailable), false);
            }

            return (Result<IReadOnlyList<CompanyAttachment>>.Ok(attachments), false);
        }
    }

    /// <summary>Route INPI de la pièce, cf. <see cref="DownloadRoute(AttachmentType, string)"/>.</summary>
    private static string? DownloadRoute(CompanyAttachment attachment) =>
        DownloadRoute(attachment.Type, Uri.EscapeDataString(attachment.Id));

    /// <summary>Opération journalisée d'un téléchargement : route INPI de la famille, sans l'id de la pièce.</summary>
    private static string DownloadOperation(CompanyAttachment attachment) =>
        "GET " + DownloadRoute(attachment.Type, "{id}");

    /// <summary>
    /// Route INPI de téléchargement d'une pièce, relative à <c>RneBaseUrl</c> (<c>…/api/</c>) : une route par
    /// famille, documentée par l'INPI (cf. docs/03 §1.1). C'est ici, et seulement ici, qu'il faut la corriger
    /// si l'INPI la fait évoluer :
    /// <list type="bullet">
    /// <item>acte : <c>GET /api/actes/{id}/download</c> — « Accéder aux Actes d'une entreprise » v3.0 (mai 2024), §D ;</item>
    /// <item>bilan : <c>GET /api/bilans/{id}/download</c> — « Accéder aux comptes annuels PDF et saisis » v4 (mai 2024), §G.</item>
    /// </list>
    /// La route <c>companies/{siren}/attachments/{id}/download</c> utilisée jusqu'en décembre 2026 n'existe pas
    /// côté INPI (404 constaté en réel le 06/12/2026).
    /// </summary>
    private static string? DownloadRoute(AttachmentType type, string id)
    {
        string? collection = type switch
        {
            AttachmentType.Acte => "actes",
            AttachmentType.Bilan => "bilans",
            _ => null,
        };

        return collection is null ? null : $"{collection}/{id}/download";
    }

    private async Task<(Result<AttachmentContent> Result, bool Unauthorized)> TryDownloadAttachmentAsync(
        Siren siren,
        CompanyAttachment attachment,
        string route,
        string token,
        CancellationToken ct)
    {
        (HttpResponseMessage? response, bool unauthorized, Error? transportError) =
            await SendAsync(HttpMethod.Get, route, token, ct);

        if (response is null)
        {
            return (Result<AttachmentContent>.Fail(transportError!), unauthorized);
        }

        // Codes documentés par l'INPI (Actes §F, comptes annuels §I) : 404 = pièce inconnue ; 403 = « l'utilisateur
        // authentifié n'a pas les habilitations nécessaires ». Seule une pièce listée « Public » arrive ici : un 403
        // signale donc un compte non habilité, pas une pièce confidentielle (refus décidé en amont, sans appel).
        // Tout autre échec = indisponibilité.
        Error? failure = response.StatusCode switch
        {
            HttpStatusCode.NotFound => AttachmentErrors.NotFound,
            HttpStatusCode.Forbidden => InpiErrors.ApiAccessNotAllowed,
            _ when !response.IsSuccessStatusCode => InpiErrors.Unavailable,
            _ => null,
        };
        if (failure is not null)
        {
            response.Dispose();
            return (Result<AttachmentContent>.Fail(failure), false);
        }

        // Vrai streaming (docs/17 §17) : la pièce n'est jamais chargée en mémoire. Seul son premier Kio est lu ici,
        // pour vérifier qu'il s'agit bien d'un PDF avant de la servir ; le reste est lu à la demande du consommateur
        // (réponse HTTP, archive F-014), sous les bornes de taille et de durée. Le flux remis possède la réponse : le
        // caller est responsable de le disposer.
        string operation = DownloadOperation(attachment);
        InpiBodyStream? body = null;
        bool handedOver = false;
        try
        {
            body = await InpiBodyStream.OpenAsync(
                response, options.Value.DocumentReadLimits, logger, operation, ownsResponse: true, ct);
            ReadOnlyMemory<byte> head = await body.PeekAsync(PdfSignatureWindow, ct);
            if (!IsPdf(head.Span))
            {
                // Page d'erreur HTML (WAF), JSON d'erreur servi en 200… : jamais relayé sous un nom .pdf.
                InpiResponseReader.LogUnexpectedBody(logger, operation, response, "un PDF (signature %PDF-)");
                return (Result<AttachmentContent>.Fail(InpiErrors.Unavailable), false);
            }

            // Les deux routes documentées servent un PDF (« Binary File ») : le type servi est toujours
            // application/pdf, quel que soit l'en-tête INPI (absent, octet-stream ou autre).
            var content = new AttachmentContent(body, PdfContentType, FileNameFor(siren, attachment));
            handedOver = true;
            return (Result<AttachmentContent>.Ok(content), false);
        }
        catch (InpiBodyReadException)
        {
            // Pièce annoncée au-delà du plafond, ou INPI muet, trop lent ou coupé avant le premier Kio : journalisé
            // par le flux. Rien n'a encore été servi : 502 propre.
            return (Result<AttachmentContent>.Fail(InpiErrors.Unavailable), false);
        }
        finally
        {
            // Rejet ou exception (annulation comprise) : le flux — qui possède la réponse — ou, s'il n'a pas pu
            // s'ouvrir, la réponse est libéré ici. Une pièce remise au caller reste ouverte.
            if (!handedOver)
            {
                if (body is not null)
                {
                    await body.DisposeAsync();
                }
                else
                {
                    response.Dispose();
                }
            }
        }
    }

    private const string PdfContentType = "application/pdf";

    /// <summary>Fenêtre de recherche de la signature PDF : les lecteurs tolèrent un préfixe parasite ≤ 1 Kio.</summary>
    private const int PdfSignatureWindow = 1024;

    /// <summary>Vrai si le début du corps porte la signature <c>%PDF-</c> (lecteurs PDF : premier Kio).</summary>
    private static bool IsPdf(ReadOnlySpan<byte> head) => head.IndexOf("%PDF-"u8) >= 0;

    /// <summary>
    /// Nom de fichier déterministe, indépendant des en-têtes INPI (non documentés) :
    /// <c>{siren}_{acte|bilan}_{dateDépôt}_{id}.pdf</c> (date omise si inconnue). L'id INPI rend le nom unique
    /// par entreprise (pas de collision dans l'archive F-014) ; il est réduit à <c>[A-Za-z0-9_-]</c>.
    /// </summary>
    internal static string FileNameFor(Siren siren, CompanyAttachment attachment)
    {
        string kind = attachment.Type == AttachmentType.Bilan ? "bilan" : "acte";
        string date = attachment.DepositedAt is { } depositedAt
            ? depositedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "_"
            : string.Empty;

        var id = new StringBuilder(attachment.Id.Length);
        foreach (char c in attachment.Id)
        {
            id.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        }

        return $"{siren.Value}_{kind}_{date}{id}.pdf";
    }

    /// <summary>
    /// Envoie une requête authentifiée. Retourne (réponse, unauthorized, erreur transport) — un seul est significatif.
    /// Seuls les en-têtes sont attendus (<see cref="HttpCompletionOption.ResponseHeadersRead"/>, couverts par le
    /// pipeline de résilience) : le corps est lu ensuite sous les bornes de <see cref="InpiOptions"/>
    /// (<see cref="InpiBodyStream"/>), jamais par HttpClient sans délai ni limite de taille.
    /// </summary>
    private async Task<(HttpResponseMessage? Response, bool Unauthorized, Error? TransportError)> SendAsync(
        HttpMethod method,
        string relativeUrl,
        string token,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, relativeUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException)
        {
            return (null, false, InpiErrors.Unavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, false, InpiErrors.Unavailable);
        }
        catch (ExecutionRejectedException)
        {
            // Rejet du pipeline de résilience (ADR-007) : délai par tentative ou total dépassé
            // (TimeoutRejectedException), circuit ouvert (BrokenCircuitException), limiteur saturé.
            return (null, false, InpiErrors.Unavailable);
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            return (null, true, InpiErrors.Unavailable);
        }

        return (response, false, null);
    }

    private async Task<Result<string>> GetTokenAsync(
        InpiAccessCredentials credentials,
        bool forceRefresh,
        CancellationToken ct)
    {
        if (!forceRefresh && tokenCache.TryGet(credentials.Username, out string? cached))
        {
            return Result<string>.Ok(cached);
        }

        Result<InpiSession> session =
            await authenticationProvider.AuthenticateAsync(credentials.Username, credentials.Password, ct);
        if (session.IsFailure)
        {
            return Result<string>.Fail(session.Error!);
        }

        // L'adapter d'authentification INPI alimente déjà ce cache ; on le refait ici pour ne pas dépendre de
        // l'implémentation du port (écriture idempotente).
        tokenCache.Store(credentials.Username, session.Value!);
        return Result<string>.Ok(session.Value!.AccessToken);
    }
}
