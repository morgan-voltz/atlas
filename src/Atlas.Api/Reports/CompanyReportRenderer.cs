using System.Globalization;
using Atlas.Application.Companies;
using Atlas.Application.Companies.GetCompanyAttachments;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace Atlas.Api.Reports;

/// <summary>
/// Génère un PDF résumé d'une fiche entreprise (F-022) : identité, NAF, adresse, dirigeants,
/// liste des documents déposés au RNE. Powered by QuestPDF (community edition).
/// </summary>
/// <remarks>
/// Ne rend que la vue de la politique de diffusion (doc 04 §12.5) : un champ masqué (listé dans
/// <see cref="DiffusionDto.MaskedFields"/>) est rendu « non diffusé », un champ absent « non communiqué », et une
/// entreprise en diffusion restreinte porte une mention de son statut.
/// </remarks>
public static class CompanyReportRenderer
{
    /// <summary>Active la licence community QuestPDF — à appeler une fois au démarrage de l'API.</summary>
    public static void Configure()
    {
        QuestPDF.Settings.License = LicenseType.Community;
    }

    public static byte[] Render(CompanyDto company, IReadOnlyList<CompanyAttachmentDto> attachments, DateTimeOffset generatedAt)
    {
        ArgumentNullException.ThrowIfNull(company);
        ArgumentNullException.ThrowIfNull(attachments);

        return Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(2, Unit.Centimetre);
                page.DefaultTextStyle(t => t.FontSize(10));

                page.Header().Column(col =>
                {
                    col.Item().Text("Fiche entreprise").FontSize(20).Bold();
                    col.Item().Text("Atlas — données INPI RNE").FontSize(10).FontColor(Colors.Grey.Darken1);
                    col.Item().PaddingTop(5).LineHorizontal(0.5f).LineColor(Colors.Grey.Lighten1);
                });

                page.Content().PaddingVertical(10).Column(col =>
                {
                    col.Spacing(15);

                    if (RestrictionNotice(company) is { } notice)
                    {
                        col.Item().Border(0.5f).BorderColor(Colors.Grey.Darken1).Padding(8)
                            .Text(notice).FontSize(9);
                    }

                    col.Item().Column(identity =>
                    {
                        identity.Spacing(3);
                        identity.Item().Text(t => { t.Span("SIREN : ").Bold(); t.Span(company.Siren); });
                        identity.Item().Text(t =>
                        {
                            t.Span("Dénomination : ").Bold();
                            t.Span(DenominationText(company));
                        });
                        if (!string.IsNullOrWhiteSpace(company.FormeJuridique))
                        {
                            identity.Item().Text(t => { t.Span("Forme juridique : ").Bold(); t.Span(company.FormeJuridique); });
                        }
                        if (!string.IsNullOrWhiteSpace(company.NafCode))
                        {
                            string label = string.IsNullOrWhiteSpace(company.NafLabel)
                                ? company.NafCode
                                : $"{company.NafCode} — {company.NafLabel}";
                            identity.Item().Text(t => { t.Span("Activité (NAF) : ").Bold(); t.Span(label); });
                        }
                        if (company.DateCreation is { } date)
                        {
                            identity.Item().Text(t => { t.Span("Date de création : ").Bold(); t.Span(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)); });
                        }
                        identity.Item().Text(t =>
                        {
                            t.Span("Statut de diffusion : ").Bold();
                            t.Span(StatutText(company.Diffusion));
                        });
                        if (company.Diffusion.OppositionProspection == true)
                        {
                            identity.Item().Text(
                                "Opposition à la prospection commerciale (art. R. 123-320 du code de commerce).");
                        }
                    });

                    bool lineMasked = IsMasked(company, "adresse.line");
                    if (company.Adresse is not null || lineMasked)
                    {
                        AddressDto? address = company.Adresse;
                        col.Item().Text("Adresse").FontSize(13).Bold();
                        col.Item().Column(addr =>
                        {
                            addr.Item().Text(
                                lineMasked ? "Adresse précise non diffusée" : address?.Line ?? "(non communiquée)");
                            string locality = string.Join(' ',
                                new[] { address?.PostalCode, address?.City }
                                    .Where(s => !string.IsNullOrWhiteSpace(s)));
                            if (locality.Length > 0)
                            {
                                addr.Item().Text(locality);
                            }
                            if (!string.IsNullOrWhiteSpace(address?.Country))
                            {
                                addr.Item().Text(address.Country);
                            }
                        });
                    }

                    if (IsMasked(company, "dirigeants"))
                    {
                        col.Item().Text("Dirigeants").FontSize(13).Bold();
                        col.Item().Text("Dirigeants non diffusés.").Italic().FontColor(Colors.Grey.Darken1);
                    }
                    else if (company.Dirigeants.Count > 0)
                    {
                        col.Item().Text("Dirigeants").FontSize(13).Bold();
                        col.Item().Column(dir =>
                        {
                            foreach (DirigeantDto d in company.Dirigeants)
                            {
                                string line = string.IsNullOrWhiteSpace(d.Qualite)
                                    ? d.Nom
                                    : $"{d.Nom} — {d.Qualite}";
                                dir.Item().Text("• " + line);
                            }
                        });
                    }

                    col.Item().Text("Documents déposés").FontSize(13).Bold();
                    if (!company.Diffusion.DocumentsDownloadable && company.Diffusion.Statut != "Diffusible")
                    {
                        col.Item().Text("Diffusion restreinte : documents non téléchargeables dans Atlas, "
                                + "libellés non affichés.")
                            .Italic().FontColor(Colors.Grey.Darken1);
                    }
                    if (attachments.Count == 0)
                    {
                        col.Item().Text("Aucun document disponible.").Italic().FontColor(Colors.Grey.Darken1);
                    }
                    else
                    {
                        col.Item().Table(table =>
                        {
                            table.ColumnsDefinition(c =>
                            {
                                c.RelativeColumn(2);
                                c.RelativeColumn(4);
                                c.RelativeColumn(2);
                            });

                            table.Header(h =>
                            {
                                h.Cell().Text("Type").Bold();
                                h.Cell().Text("Libellé").Bold();
                                h.Cell().Text("Dépôt").Bold();
                            });

                            foreach (CompanyAttachmentDto a in attachments)
                            {
                                table.Cell().Text(a.Type);
                                table.Cell().Text(a.IsConfidential ? a.Name + " (confidentiel)" : a.Name);
                                table.Cell().Text(a.DepositedAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "—");
                            }
                        });
                    }
                });

                page.Footer().AlignCenter().Text(t =>
                {
                    t.Span("Généré par Atlas le ").FontSize(9).FontColor(Colors.Grey.Darken1);
                    t.Span(generatedAt.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture))
                        .FontSize(9).FontColor(Colors.Grey.Darken1);
                });
            });
        }).GeneratePdf();
    }

    private static bool IsMasked(CompanyDto company, string path) =>
        company.Diffusion.MaskedFields.Contains(path, StringComparer.Ordinal);

    /// <summary>
    /// Masquée : « non diffusée » suivi du motif exact (le statut inconnu n'est pas une diffusion partielle).
    /// </summary>
    private static string DenominationText(CompanyDto company)
    {
        if (IsMasked(company, "denomination"))
        {
            return company.Diffusion.Statut == "Partielle"
                ? "non diffusée (diffusion partielle)"
                : "non diffusée (statut de diffusion non communiqué)";
        }

        return company.Denomination ?? "(non communiquée)";
    }

    private static string StatutText(DiffusionDto diffusion) => diffusion.Statut switch
    {
        "Diffusible" => "diffusible",
        "Partielle" => "diffusion partielle",
        _ => "non communiqué par le registre (traité comme restreint)",
    };

    /// <summary>
    /// Mention d'une entreprise en diffusion restreinte. Elle n'affirme pas la cause : l'opposition peut porter sur
    /// l'identité de la personne (al. 2 de l'art. R. 123-232-1 C. com.) ou sur le siège ou un établissement
    /// (al. 3). Les textes « entrepreneur individuel » ne dépendent que du type de personne lu au registre.
    /// </summary>
    private static string? RestrictionNotice(CompanyDto company)
    {
        DiffusionDto diffusion = company.Diffusion;
        if (diffusion.Statut == "Diffusible")
        {
            return null;
        }

        bool partielle = diffusion.Statut == "Partielle";
        string entreprise = diffusion.TypePersonne == "Physique" ? "cet entrepreneur individuel" : "cette entreprise";
        return diffusion.Niveau switch
        {
            "AdresseMasquee" when partielle =>
                "Diffusion partielle : l'adresse précise de cette entreprise n'est pas diffusée "
                + "(art. R. 123-232-1 du code de commerce).",
            "AdresseMasquee" =>
                "Statut de diffusion non communiqué par le registre : par précaution, l'adresse précise de cette "
                + "entreprise n'est pas indiquée.",
            _ when partielle =>
                $"Diffusion partielle : l'identité de {entreprise} n'est pas diffusée (art. R. 123-232-1 du code de "
                + "commerce). Ce rapport n'indique ni son nom, ni son nom commercial, ni son adresse précise, ni ses "
                + "dirigeants.",
            _ =>
                "Statut de diffusion non communiqué par le registre : par précaution, ce rapport n'indique ni "
                + "l'identité, ni l'adresse précise, ni les dirigeants de cette entreprise.",
        };
    }
}
