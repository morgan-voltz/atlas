using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Atlas.App.Models;
using Atlas.App.Services;
using Atlas.Shared.Result;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using DomainSiren = Atlas.Domain.Companies.Siren;

namespace Atlas.App.Presentation.Controls;

/// <summary>
/// Fiche entreprise (doc 12 §4). Port XAML de CompanyDetail.razor. Charge <c>GET /companies/{siren}</c>
/// et gère les états honnêtes (chargement / INPI non connecté / introuvable / erreur / chargée).
/// </summary>
public sealed partial class CompanyDetail : UserControl
{
    private static readonly CultureInfo Culture = new("fr-FR");

    /// <summary>Espacement des puces du <c>WrapPanel</c> (horizontal et entre deux lignes).</summary>
    private static readonly Thickness MetaSpacing = new(0, 0, 8, 6);

    private readonly AtlasApiClient _api = AppServices.Get<AtlasApiClient>();
    private ActionMode _actionMode = ActionMode.None;
    private string _loadedSiren = string.Empty;
    private CompanyResponse? _company;
    private bool _isFavorite;
    private bool _followBusy;

    public CompanyDetail()
    {
        this.InitializeComponent();
    }

    /// <summary>Demande au host de naviguer vers le Profil (pour connecter INPI).</summary>
    public event EventHandler? ProfilRequested;

    /// <summary>Levé après un ajout/retrait de favori (pour rafraîchir une liste hôte).</summary>
    public event EventHandler? FavoriteChanged;

    public static readonly DependencyProperty SirenProperty =
        DependencyProperty.Register(nameof(Siren), typeof(string), typeof(CompanyDetail),
            new PropertyMetadata(string.Empty, OnSirenChanged));

    /// <summary>SIREN à charger (vide = rien affiché).</summary>
    public string Siren
    {
        get => (string)GetValue(SirenProperty);
        set => SetValue(SirenProperty, value);
    }

    private static async void OnSirenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var detail = (CompanyDetail)d;
        if (e.NewValue is string s && s != detail._loadedSiren)
        {
            await detail.LoadAsync(s);
        }
    }

    private async void OnMessageAction(object sender, RoutedEventArgs e)
    {
        switch (_actionMode)
        {
            case ActionMode.Retry:
                await LoadAsync(_loadedSiren);
                break;
            case ActionMode.Profil:
                ProfilRequested?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    private async Task LoadAsync(string sirenValue)
    {
        _loadedSiren = sirenValue;

        if (string.IsNullOrWhiteSpace(sirenValue))
        {
            ShowOnly(null);
            return;
        }

        if (DomainSiren.Create(sirenValue) is not { IsSuccess: true } parsed)
        {
            ShowMessage("SIREN invalide", "Le SIREN doit comporter 9 chiffres avec une clé de contrôle valide.", ActionMode.None);
            return;
        }

        ShowOnly(LoadingPanel);

        Result<CompanyResponse> result = await _api.GetCompanyAsync(parsed.Value);
        if (sirenValue != _loadedSiren)
        {
            return; // un autre SIREN a été demandé entre-temps
        }

        if (result.IsSuccess)
        {
            ShowLoaded(result.Value);
            await RefreshFavoriteAsync();
            return;
        }

        switch (result.Error?.Code)
        {
            case "inpi.not_connected":
                ShowMessage("Connectez votre compte INPI", "Les fiches viennent du RNE (INPI). Renseignez vos identifiants dans le Profil.", ActionMode.Profil, "Aller au profil");
                break;
            case "companies.not_found":
                ShowMessage("Aucune entreprise pour ce SIREN", result.Error.Message, ActionMode.None);
                break;
            default:
                ShowMessage("Chargement impossible", result.Error?.Message ?? "Une erreur est survenue.", ActionMode.Retry, "Réessayer");
                break;
        }
    }

    private void ShowLoaded(CompanyResponse company)
    {
        ShowOnly(LoadedPanel);
        _company = company;
        _isFavorite = false;
        UpdateFollowButton();

        // Fiche déjà masquée par l'API (doc 04 §12.5) : on dit ce qui manque, sans en affirmer la cause.
        NameText.Text = DiffusionPresentation.Heading(company);

        string? subtitle = DiffusionPresentation.Subtitle(company);
        SubtitleText.Text = subtitle ?? string.Empty;
        SubtitleText.Visibility = subtitle is null ? Visibility.Collapsed : Visibility.Visible;

        MetaPanel.Children.Clear();
        if (!string.IsNullOrWhiteSpace(company.FormeJuridique))
        {
            MetaPanel.Children.Add(new Chip
            {
                Text = company.FormeJuridique!,
                Tone = ChipTone.Info,
                Margin = MetaSpacing,
            });
        }

        if (DiffusionPresentation.StatusChip(company) is { } statusChip)
        {
            MetaPanel.Children.Add(new Chip { Text = statusChip, Tone = ChipTone.Neutral, Margin = MetaSpacing });
        }

        if (company.Diffusion?.OppositionProspection == true)
        {
            MetaPanel.Children.Add(new Chip
            {
                Text = DiffusionPresentation.OppositionProspectionChip,
                Tone = ChipTone.Neutral,
                Margin = MetaSpacing,
            });

            // Référence légale visible (jamais une infobulle seule, doc 06), qui passe à la ligne avec les puces.
            MetaPanel.Children.Add(new TextBlock
            {
                Text = DiffusionPresentation.OppositionProspectionReference,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = MetaSpacing,
                Opacity = 0.8,
            });
        }

        string? caveat = DiffusionPresentation.Caveat(company);
        CaveatText.Text = caveat ?? string.Empty;
        CaveatPanel.Visibility = caveat is null ? Visibility.Collapsed : Visibility.Visible;
        // Nom porté par le TextBlock (un Border n'a pas de pair d'automatisation) : la note est lue une fois, annoncée
        // comme telle.
        AutomationProperties.SetName(CaveatText, caveat is null ? string.Empty : $"Note : {caveat}");

        FactsPanel.Children.Clear();
        if (!string.IsNullOrWhiteSpace(company.NafCode))
        {
            string naf = string.IsNullOrWhiteSpace(company.NafLabel) ? company.NafCode! : $"{company.NafCode} — {company.NafLabel}";
            FactsPanel.Children.Add(Field("Activité (NAF)", naf));
        }

        if (company.DateCreation is { } created)
        {
            FactsPanel.Children.Add(Field("Création", created.ToString("d MMMM yyyy", Culture)));
        }

        if (DiffusionPresentation.FormatAddress(company) is { } addr)
        {
            FactsPanel.Children.Add(Field(DiffusionPresentation.AddressLabel(company), addr));
        }

        // Section Dirigeants : masquée quand seul le SIREN est diffusé (mode strict).
        bool hasDirigeants = company.Dirigeants.Count > 0;
        DirigeantsSection.Visibility = DiffusionPresentation.ShowDirigeantsSection(company)
            ? Visibility.Visible
            : Visibility.Collapsed;
        DirigeantsSection.Indicator = hasDirigeants ? company.Dirigeants.Count.ToString(Culture) : null;
        DirigeantsSection.EmptyMessage = DiffusionPresentation.DirigeantsEmptyMessage(company);
        DirigeantsSection.State = hasDirigeants ? SectionState.Loaded : SectionState.CoverageEmpty;
        DirigeantsSection.SectionContent = hasDirigeants ? BuildDirigeants(company.Dirigeants) : null;
    }

    private async Task RefreshFavoriteAsync()
    {
        if (_company is null)
        {
            return;
        }

        // Les favoris sont en base locale (pas d'INPI) ; un échec ne casse pas la fiche.
        Result<IReadOnlyList<CompanyFavoriteResponse>> favs = await _api.GetFavoriteCompaniesAsync();
        if (favs.IsSuccess)
        {
            _isFavorite = favs.Value.Any(f => f.Siren == _company.Siren);
            UpdateFollowButton();
        }
    }

    private async void OnToggleFollow(object sender, RoutedEventArgs e)
    {
        if (_company is null || _followBusy)
        {
            return;
        }

        _followBusy = true;
        FollowButton.IsEnabled = false;

        Result result = _isFavorite
            ? await _api.RemoveFavoriteCompanyAsync(_company.Siren)
            : await _api.AddFavoriteCompanyAsync(_company.Siren);

        if (result.IsSuccess)
        {
            _isFavorite = !_isFavorite;
            UpdateFollowButton();
            FavoriteChanged?.Invoke(this, EventArgs.Empty);
        }

        _followBusy = false;
        FollowButton.IsEnabled = true;
    }

    private void UpdateFollowButton() => FollowButton.Content = _isFavorite ? "★ Suivi" : "☆ Suivre";

    private static StackPanel BuildDirigeants(IReadOnlyList<DirigeantResponse> dirigeants)
    {
        var panel = new StackPanel { Spacing = 6 };
        foreach (DirigeantResponse d in dirigeants)
        {
            var row = new StackPanel { Spacing = 1 };
            // Foreground laissé au défaut thème (lisible clair/sombre) ; le bloc vit sur une surface.
            row.Children.Add(new TextBlock { Text = d.Nom, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            if (!string.IsNullOrWhiteSpace(d.Qualite))
            {
                row.Children.Add(new TextBlock { Text = d.Qualite, FontSize = 13, Opacity = 0.75 });
            }

            panel.Children.Add(row);
        }

        return panel;
    }

    private static LabeledField Field(string label, string value) => new() { Label = label, FieldContent = value };

    private void ShowMessage(string title, string sub, ActionMode mode, string? actionLabel = null)
    {
        ShowOnly(MessagePanel);
        MessageTitle.Text = title;
        MessageSub.Text = sub;
        _actionMode = mode;
        if (mode == ActionMode.None || actionLabel is null)
        {
            MessageAction.Visibility = Visibility.Collapsed;
        }
        else
        {
            MessageAction.Content = actionLabel;
            MessageAction.Visibility = Visibility.Visible;
        }
    }

    private void ShowOnly(FrameworkElement? panel)
    {
        LoadingPanel.Visibility = panel == LoadingPanel ? Visibility.Visible : Visibility.Collapsed;
        MessagePanel.Visibility = panel == MessagePanel ? Visibility.Visible : Visibility.Collapsed;
        LoadedPanel.Visibility = panel == LoadedPanel ? Visibility.Visible : Visibility.Collapsed;
    }

    private enum ActionMode
    {
        None,
        Retry,
        Profil,
    }
}
