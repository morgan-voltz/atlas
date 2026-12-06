using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Atlas.Domain.Companies;
using Atlas.Domain.Companies.Attachments;
using Atlas.Domain.Inpi;
using Atlas.Shared.Result;
using Microsoft.Extensions.Caching.Memory;

namespace Atlas.Infrastructure.Inpi.Rne;

/// <summary>
/// Lecture entreprise via le RNE (fiche par SIREN, recherche par dénomination, actes &amp; bilans).
/// Le token Bearer est mis en cache (par compte INPI) jusqu'à peu avant son expiration ; en cas
/// de 401, on ré-authentifie une fois. Actes et bilans se listent par une route commune
/// (<see cref="RneAttachmentMapper"/>) mais se téléchargent par des routes distinctes (<see cref="DownloadRoute"/>).
/// </summary>
internal sealed class RneCompanyProvider(
    HttpClient httpClient,
    IInpiAuthenticationProvider authenticationProvider,
    IMemoryCache cache) : ICompanyDataProvider
{
    private static readonly TimeSpan TokenExpiryMargin = TimeSpan.FromMinutes(1);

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

            JsonElement body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            return body.ValueKind != JsonValueKind.Object
                ? (Result<UniteLegale>.Fail(InpiErrors.Unavailable), false)
                : (Result<UniteLegale>.Ok(RneCompanyMapper.Map(siren, body)), false);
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

            JsonElement body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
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

            var page = new PagedResult<CompanySummary>(summaries, query.Page, query.PageSize, summaries.Count);
            return (Ok(page), false);
        }

        static Result<PagedResult<CompanySummary>> Ok(PagedResult<CompanySummary> value) =>
            Result<PagedResult<CompanySummary>>.Ok(value);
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

            if (!response.IsSuccessStatusCode)
            {
                return (Result<IReadOnlyList<CompanyAttachment>>.Fail(InpiErrors.Unavailable), false);
            }

            JsonElement body;
            try
            {
                body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            }
            catch (JsonException)
            {
                return (Result<IReadOnlyList<CompanyAttachment>>.Fail(InpiErrors.Unavailable), false);
            }

            // Structure hors contrat documenté → indisponibilité plutôt qu'une liste vide trompeuse.
            List<CompanyAttachment>? attachments = RneAttachmentMapper.Map(body);
            return attachments is null
                ? (Result<IReadOnlyList<CompanyAttachment>>.Fail(InpiErrors.Unavailable), false)
                : (Result<IReadOnlyList<CompanyAttachment>>.Ok(attachments), false);
        }
    }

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
    private static string? DownloadRoute(CompanyAttachment attachment)
    {
        string? collection = attachment.Type switch
        {
            AttachmentType.Acte => "actes",
            AttachmentType.Bilan => "bilans",
            _ => null,
        };

        return collection is null ? null : $"{collection}/{Uri.EscapeDataString(attachment.Id)}/download";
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

        // Codes documentés par l'INPI : 404 = pièce inconnue ; 403 = compte non habilité à cette pièce
        // (réservée aux entités habilitées, i.e. confidentielle) ; tout autre échec = indisponibilité.
        Error? failure = response.StatusCode switch
        {
            HttpStatusCode.NotFound => AttachmentErrors.NotFound,
            HttpStatusCode.Forbidden => AttachmentErrors.Confidential,
            _ when !response.IsSuccessStatusCode => InpiErrors.Unavailable,
            _ => null,
        };
        if (failure is not null)
        {
            response.Dispose();
            return (Result<AttachmentContent>.Fail(failure), false);
        }

        // Le caller est responsable de disposer le Stream (et donc indirectement la response).
        Stream stream = await response.Content.ReadAsStreamAsync(ct);
        var content = new AttachmentContent(stream, ContentTypeOf(response), FileNameFor(siren, attachment));
        return (Result<AttachmentContent>.Ok(content), false);
    }

    /// <summary>Les deux routes documentées servent un PDF : un type absent ou générique est normalisé.</summary>
    private static string ContentTypeOf(HttpResponseMessage response)
    {
        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        return string.IsNullOrWhiteSpace(mediaType)
            || string.Equals(mediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase)
            ? "application/pdf"
            : mediaType;
    }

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

    /// <summary>Envoie une requête authentifiée. Retourne (réponse, unauthorized, erreur transport) — un seul est significatif.</summary>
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
            response = await httpClient.SendAsync(request, ct);
        }
        catch (HttpRequestException)
        {
            return (null, false, InpiErrors.Unavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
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
        string cacheKey = "inpi:token:" + credentials.Username;

        if (!forceRefresh && cache.TryGetValue(cacheKey, out string? cached) && !string.IsNullOrEmpty(cached))
        {
            return Result<string>.Ok(cached);
        }

        Result<InpiSession> session =
            await authenticationProvider.AuthenticateAsync(credentials.Username, credentials.Password, ct);
        if (session.IsFailure)
        {
            return Result<string>.Fail(session.Error!);
        }

        InpiSession value = session.Value!;
        TimeSpan ttl = value.ExpiresAt - DateTimeOffset.UtcNow - TokenExpiryMargin;
        if (ttl > TimeSpan.Zero)
        {
            cache.Set(cacheKey, value.AccessToken, ttl);
        }

        return Result<string>.Ok(value.AccessToken);
    }
}
