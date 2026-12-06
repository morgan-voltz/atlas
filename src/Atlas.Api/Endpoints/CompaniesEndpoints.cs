using Atlas.Api.Reports;
using Atlas.Api.Security;
using Atlas.Application.Companies;
using Atlas.Application.Companies.DownloadCompanyAttachment;
using Atlas.Application.Companies.GetCompanyAttachments;
using Atlas.Application.Companies.GetCompanyBySiren;
using Atlas.Application.Companies.GetCompanyReport;
using Atlas.Application.Companies.SearchCompaniesByName;
using Atlas.Domain.Companies.Attachments;
using Atlas.Shared.Result;
using MediatR;

namespace Atlas.Api.Endpoints;

internal static class CompaniesEndpoints
{
    public static IEndpointRouteBuilder MapCompaniesEndpoints(this IEndpointRouteBuilder routes)
    {
        // Cache-Control: no-store (doc 04 §12.5) : une fiche, un résultat ou un document RNE ne doit survivre dans
        // aucun cache (navigateur, proxy) au-delà de la réponse — un statut de diffusion peut changer.
        RouteGroupBuilder group = routes.MapGroup("/companies").WithTags("Companies").RequireAuthorization()
            .WithNoStore();

        group.MapGet("/", SearchByNameAsync);
        group.MapGet("/{siren}", GetBySirenAsync);
        // F-013 — actes et bilans. La fiche est lue d'abord (politique de diffusion, doc 04 §12.5) : liste refusée
        // en mode strict, téléchargement refusé hors fiche complète (403 companies.diffusion_restreinte). Le
        // téléchargement ne prend que l'id (opaque, issu de la liste) : la famille acte/bilan, qui choisit la route
        // INPI, et la confidentialité sont résolues côté serveur dans la liste du SIREN (cf.
        // DownloadCompanyAttachmentHandler) — 404 si l'id n'y figure pas, 403 si non public.
        // Rate limiting dédié (M3) : liste = 2 appels INPI (fiche + liste) ; téléchargement = 3 appels (fiche, liste,
        // pièce) et un PDF en mémoire par requête.
        group.MapGet("/{siren}/attachments", GetAttachmentsAsync).RequireRateLimiting(RateLimitOptions.ExpensivePolicy);
        group.MapGet("/{siren}/attachments/{attachmentId}/download", DownloadAttachmentAsync)
            .RequireRateLimiting(RateLimitOptions.ExpensivePolicy);
        // F-022 — rapport PDF de fiche entreprise. Rate limiting dédié (M3) : génération PDF + 2 appels INPI.
        group.MapGet("/{siren}/report.pdf", DownloadReportPdfAsync).RequireRateLimiting(RateLimitOptions.ExpensivePolicy);

        return routes;
    }

    private static async Task<IResult> SearchByNameAsync(
        string? name,
        int? page,
        int? pageSize,
        CurrentUser user,
        ISender sender,
        CancellationToken ct)
    {
        var query = new SearchCompaniesByNameQuery(user.Id, name ?? string.Empty, page ?? 1, pageSize ?? 20);
        Result<PagedResult<CompanySummaryDto>> result = await sender.Send(query, ct);
        return result.IsSuccess ? Results.Ok(result.Value) : result.Error!.ToProblem();
    }

    private static async Task<IResult> GetBySirenAsync(
        string siren,
        CurrentUser user,
        ISender sender,
        CancellationToken ct)
    {
        Result<CompanyDto> result = await sender.Send(new GetCompanyBySirenQuery(user.Id, siren), ct);
        return result.IsSuccess ? Results.Ok(result.Value) : result.Error!.ToProblem();
    }

    private static async Task<IResult> GetAttachmentsAsync(
        string siren,
        CurrentUser user,
        ISender sender,
        CancellationToken ct)
    {
        Result<IReadOnlyList<CompanyAttachmentDto>> result =
            await sender.Send(new GetCompanyAttachmentsQuery(user.Id, siren), ct);
        return result.IsSuccess ? Results.Ok(result.Value) : result.Error!.ToProblem();
    }

    private static async Task<IResult> DownloadAttachmentAsync(
        string siren,
        string attachmentId,
        CurrentUser user,
        ISender sender,
        CancellationToken ct)
    {
        Result<AttachmentContent> result =
            await sender.Send(new DownloadCompanyAttachmentQuery(user.Id, siren, attachmentId), ct);

        if (result.IsFailure)
        {
            return result.Error!.ToProblem();
        }

        AttachmentContent content = result.Value!;
        // Streamé directement vers le client. ASP.NET dispose le stream à la fin de la réponse.
        return Results.Stream(content.Stream, content.ContentType, content.FileName);
    }

    private static async Task<IResult> DownloadReportPdfAsync(
        string siren,
        CurrentUser user,
        ISender sender,
        TimeProvider clock,
        CancellationToken ct)
    {
        // Fiche et pièces soumises à la politique de diffusion (GetCompanyReportHandler) : 403 en mode strict pour
        // une entité restreinte ; pièces best-effort (liste en échec = liste vide).
        Result<CompanyReportDto> report = await sender.Send(new GetCompanyReportQuery(user.Id, siren), ct);
        if (report.IsFailure)
        {
            return report.Error!.ToProblem();
        }

        byte[] pdf = CompanyReportRenderer.Render(report.Value!.Company, report.Value!.Attachments, clock.GetUtcNow());
        return Results.File(pdf, "application/pdf", $"atlas-{report.Value!.Company.Siren}.pdf");
    }
}
