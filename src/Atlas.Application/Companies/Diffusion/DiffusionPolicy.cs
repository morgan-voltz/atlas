using Atlas.Domain.Companies;
using Atlas.Domain.Companies.Attachments;
using Atlas.Domain.Favorites;
using Microsoft.Extensions.Logging;

namespace Atlas.Application.Companies.Diffusion;

/// <summary>
/// Politique de diffusion des données RNE, <b>unique</b> (doc 04 §12.5, glossaire §12.14) : décide du niveau de
/// diffusion d'une unité légale et produit la seule vue qu'Atlas peut exposer, notifier ou conserver.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Statut effectif : celui lu (fail-closed) par l'adaptateur, forcé à « diffusion partielle » pour les SIREN de
/// la liste d'opposition locale (<see cref="DiffusionSettings.SirensRestreints"/>).</item>
/// <item>Niveau : <see cref="NiveauFor"/> (table de décision §12.5) ; statut inconnu = restreint ; type inconnu =
/// personne physique.</item>
/// <item>Vue : recopie par liste blanche (<see cref="Apply"/>), avec la part conservable indépendante du mode.</item>
/// </list>
/// Journaux : SIREN, type, niveau, compteurs — jamais un nom, une adresse ou un dirigeant.
/// </remarks>
internal sealed class DiffusionPolicy(DiffusionSettings settings, ILogger<DiffusionPolicy> logger)
{
    public DiffusionMode Mode => settings.Mode;

    /// <summary>
    /// Niveau de diffusion (table de décision de doc 04 §12.5). Un statut autre que « O » est restreint ; en mode
    /// minimal, seule une personne morale <b>identifiée comme telle</b> garde son identité ; toute valeur de mode non
    /// prévue retombe sur le niveau le plus restrictif.
    /// </summary>
    public NiveauDiffusion NiveauFor(StatutDiffusion statut, TypePersonne type)
    {
        if (statut == StatutDiffusion.Diffusible)
        {
            return NiveauDiffusion.FicheComplete;
        }

        return settings.Mode switch
        {
            DiffusionMode.Minimale when type == TypePersonne.Morale => NiveauDiffusion.AdresseMasquee,
            DiffusionMode.Minimale => NiveauDiffusion.IdentiteMasquee,
            DiffusionMode.Stricte => NiveauDiffusion.SirenSeul,
            _ => NiveauDiffusion.SirenSeul,
        };
    }

    /// <summary>
    /// Seul producteur de <see cref="UniteLegaleDiffusable"/> : nouvelle vue construite champ par champ selon le
    /// niveau (aucune copie de l'objet source). Journalise en Warning un statut inconnu (SIREN et type seulement).
    /// </summary>
    public UniteLegaleDiffusable Apply(UniteLegale uniteLegale)
    {
        ArgumentNullException.ThrowIfNull(uniteLegale);

        (StatutDiffusion statut, TypePersonne type) =
            Effective(uniteLegale.Siren, uniteLegale.StatutDiffusion, uniteLegale.TypePersonne);
        NiveauDiffusion niveau = NiveauFor(statut, type);

        if (statut == StatutDiffusion.Inconnu && logger.IsEnabled(LogLevel.Warning))
        {
            logger.LogWarning(
                "Diffusion : statut absent ou non reconnu pour le SIREN {Siren} (type {TypePersonne}) — "
                + "traité comme restreint (fail-closed), niveau {Niveau}.",
                uniteLegale.Siren.Value,
                type,
                niveau);
        }

        bool identity = niveau is NiveauDiffusion.FicheComplete or NiveauDiffusion.AdresseMasquee;
        bool preciseAddress = niveau == NiveauDiffusion.FicheComplete;
        bool unitInformation = niveau != NiveauDiffusion.SirenSeul;

        MaskedFields masked = MaskedFields.None;
        if (!identity)
        {
            masked |= MaskedFields.Denomination | MaskedFields.Dirigeants;
        }

        if (!preciseAddress)
        {
            masked |= MaskedFields.AddressLine | MaskedFields.PostalCode;
        }

        if (!unitInformation)
        {
            masked |= MaskedFields.FormeJuridique | MaskedFields.ActivitePrincipale | MaskedFields.DateCreation
                | MaskedFields.City | MaskedFields.Country | MaskedFields.TypePersonne
                | MaskedFields.OppositionProspection;
        }

        Address? source = uniteLegale.Adresse;
        Address? adresse = source is null || !unitInformation
            ? null
            : new Address(
                Line: preciseAddress ? source.Line : null,
                PostalCode: preciseAddress ? source.PostalCode : null,
                City: source.City,
                Country: source.Country);
        if (adresse is { Line: null, PostalCode: null, City: null, Country: null })
        {
            adresse = null;
        }

        return new UniteLegaleDiffusable(
            Siren: uniteLegale.Siren,
            StatutDiffusion: statut,
            Niveau: niveau,
            Masked: masked,
            TypePersonne: unitInformation ? type : null,
            Denomination: identity ? uniteLegale.Denomination : null,
            FormeJuridique: unitInformation ? uniteLegale.FormeJuridique : null,
            ActivitePrincipale: unitInformation ? CopyNaf(uniteLegale.ActivitePrincipale) : null,
            Adresse: adresse,
            DateCreation: unitInformation ? uniteLegale.DateCreation : null,
            Dirigeants: identity ? CopyDirigeants(uniteLegale.Dirigeants) : [],
            OppositionProspection: unitInformation ? uniteLegale.OppositionProspection : null,
            Conservable: Conservable(uniteLegale, statut));
    }

    /// <summary>
    /// Recherche par nom : <c>null</c> si l'élément doit être <b>exclu</b> (entrepreneur individuel ou type inconnu
    /// restreint, toute entité restreinte en mode strict) ; sinon vue par liste blanche.
    /// </summary>
    public CompanySummaryDiffusable? ApplyToSummary(CompanySummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);

        (StatutDiffusion statut, TypePersonne type) =
            Effective(summary.Siren, summary.StatutDiffusion, summary.TypePersonne);
        NiveauDiffusion niveau = NiveauFor(statut, type);
        if (niveau is not (NiveauDiffusion.FicheComplete or NiveauDiffusion.AdresseMasquee))
        {
            return null;
        }

        return new CompanySummaryDiffusable(
            summary.Siren,
            statut,
            niveau,
            summary.Denomination,
            summary.Ville,
            CopyNaf(summary.ActivitePrincipale));
    }

    /// <summary>
    /// Alertes F-019 : pour une entité restreinte, les changements sont transmis <b>sans leurs valeurs</b> (nom du
    /// champ seulement), quel que soit le mode et le champ.
    /// </summary>
    public static IReadOnlyList<CompanyFavoriteChange> ForAlert(
        UniteLegaleDiffusable view,
        IReadOnlyList<CompanyFavoriteChange> changes)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(changes);

        return view.IsRestricted
            ? [.. changes.Select(change => CompanyFavoriteChange.Withheld(change.Field))]
            : changes;
    }

    /// <summary>
    /// Libellé d'une pièce : libellé INPI en fiche complète ; libellé neutre sinon (« Acte », « Comptes annuels »,
    /// « Document ») — un libellé d'acte, voire un nom de fichier déposé, peut contenir le nom de la personne.
    /// </summary>
    public static string AttachmentLabel(UniteLegaleDiffusable view, CompanyAttachment attachment)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(attachment);

        if (view.Niveau == NiveauDiffusion.FicheComplete)
        {
            return attachment.Name;
        }

        return attachment.Type switch
        {
            AttachmentType.Acte => "Acte",
            AttachmentType.Bilan => "Comptes annuels",
            _ => "Document",
        };
    }

    /// <summary>
    /// Statut et type effectifs : l'opposition locale force la diffusion partielle d'une personne physique.
    /// </summary>
    private (StatutDiffusion Statut, TypePersonne Type) Effective(
        Siren siren,
        StatutDiffusion statut,
        TypePersonne type)
    {
        if (!settings.SirensRestreints.Contains(siren))
        {
            return (statut, type);
        }

        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug("Diffusion : SIREN {Siren} restreint par la liste d'opposition locale.", siren.Value);
        }

        return (StatutDiffusion.Partielle, TypePersonne.Physique);
    }

    /// <summary>
    /// Part conservable, indépendante du mode : identité complète pour une entité diffusible ; forme juridique et
    /// activité seulement pour une entité restreinte.
    /// </summary>
    private static UniteLegaleConservable Conservable(UniteLegale uniteLegale, StatutDiffusion statut) =>
        statut == StatutDiffusion.Diffusible
            ? new UniteLegaleConservable(
                IdentityWithheld: false,
                uniteLegale.Denomination,
                uniteLegale.FormeJuridique,
                uniteLegale.ActivitePrincipale?.Code,
                uniteLegale.Adresse?.Line,
                CopyDirigeants(uniteLegale.Dirigeants))
            : new UniteLegaleConservable(
                IdentityWithheld: true,
                Denomination: null,
                uniteLegale.FormeJuridique,
                uniteLegale.ActivitePrincipale?.Code,
                AdresseLine: null,
                Dirigeants: []);

    // Copies par liste blanche : un champ ajouté demain à Naf ou à Dirigeant (date de naissance, domicile…) ne passe
    // pas sans être classé ici (le constructeur positionnel casse la compilation, le test de classification échoue).
    private static Naf? CopyNaf(Naf? naf) => naf is { } value ? new Naf(value.Code, value.Label) : null;

    private static List<Dirigeant> CopyDirigeants(IReadOnlyList<Dirigeant> dirigeants) =>
        [.. dirigeants.Select(dirigeant => new Dirigeant(dirigeant.Nom, dirigeant.Qualite))];
}
