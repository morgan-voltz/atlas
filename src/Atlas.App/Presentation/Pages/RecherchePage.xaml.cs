using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Atlas.App.Models;
using Atlas.App.Presentation.Controls;
using Atlas.App.Services;
using Atlas.Shared.Result;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using DomainSiren = Atlas.Domain.Companies.Siren;

namespace Atlas.App.Presentation.Pages;

/// <summary>
/// Destination Recherche (doc 12 §7 / doc 14 §3). U4.1 : câblée à <c>GET /companies?name=</c> via
/// <see cref="AtlasApiClient"/> (données réelles), avec états chargement / vide / erreur (doc 12 §14). Champ unique
/// intelligent : 9 chiffres validés par Luhn = SIREN, proposé en accès direct à la fiche
/// (<c>GET /companies/{siren}</c>, via <see cref="CompanyDetail"/>) — seul accès à un entrepreneur individuel en
/// diffusion restreinte, que la recherche par nom ne liste jamais (doc 04 §12.5).
/// </summary>
public sealed partial class RecherchePage : Page
{
    private const int MinQueryLength = 2;
    private const string IdleMessage = "Tapez un nom d'entreprise ou un SIREN pour lancer une recherche.";

    private readonly AtlasApiClient _api = AppServices.Get<AtlasApiClient>();
    private readonly Dictionary<CompanySummaryCard, CompanySummaryResponse> _cards = new();

    // Anti-rebond : on n'interroge l'API qu'après une courte pause de frappe — évite une requête
    // par caractère (et les 500 du backend sur des termes partiels), allège le serveur.
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(350) };

    private CancellationTokenSource? _cts;
    private string _lastQuery = string.Empty;
    private string? _directSiren;

    public RecherchePage()
    {
        this.InitializeComponent();
        CoverageNote.Text = DiffusionPresentation.SearchCoverageNote;
        _debounce.Tick += OnDebounceTick;
        this.Loaded += (_, _) =>
        {
            ListDetail.BackRequested += (_, _) => OnBackToList();
            Detail.ProfilRequested += (_, _) => this.Frame?.Navigate(typeof(ProfilPage));
            ShowMessage(IdleMessage);
        };
    }

    private void OnQueryChanged(object sender, TextChangedEventArgs e)
    {
        // Relance le minuteur à chaque frappe ; la recherche part quand la frappe se stabilise.
        _debounce.Stop();
        _debounce.Start();
    }

    private async void OnDebounceTick(object? sender, object e)
    {
        _debounce.Stop();
        await SearchAsync(Query.Text.Trim());
    }

    private async void OnRetry(object sender, RoutedEventArgs e) => await SearchAsync(_lastQuery);

    private async Task SearchAsync(string query)
    {
        _lastQuery = query;

        // Annule la requête précédente encore en vol.
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;

        if (query.Length < MinQueryLength)
        {
            ClearSelection();
            ResetCards();
            ShowMessage(IdleMessage);
            return;
        }

        // Champ unique intelligent (doc 12 §7) : un SIREN valide n'est jamais cherché comme un nom.
        if (AsSiren(query) is { } siren)
        {
            ShowDirectAccess(siren);
            return;
        }

        ShowLoading();

        Result<IReadOnlyList<CompanySummaryResponse>> result;
        try
        {
            result = await _api.SearchCompaniesAsync(query, ct);
        }
        catch (OperationCanceledException)
        {
            return; // Une frappe plus récente a pris le relais.
        }

        if (ct.IsCancellationRequested)
        {
            return;
        }

        if (result.IsFailure)
        {
            ShowError(result.Error?.Message ?? "La recherche a échoué.");
            return;
        }

        Render(result.Value);
    }

    private void Render(IReadOnlyList<CompanySummaryResponse> companies)
    {
        ClearSelection();
        ResetCards();

        if (companies.Count == 0)
        {
            ShowMessage($"Aucun résultat pour « {_lastQuery} ».");
            return;
        }

        HideStatus();
        foreach (CompanySummaryResponse company in companies)
        {
            var card = new CompanySummaryCard { Company = company };
            card.Tapped += OnResultTapped;
            _cards[card] = company;
            Results.Children.Add(card);
        }
    }

    /// <summary>
    /// SIREN reconnu : chiffres et espaces seulement, 9 chiffres, clé de Luhn valide. Sinon <c>null</c> — un nombre qui
    /// échoue à Luhn n'est pas présenté comme un SIREN (repli sur la recherche par nom, doc 12 §7).
    /// </summary>
    private static string? AsSiren(string query)
    {
        if (!query.All(c => char.IsAsciiDigit(c) || c == ' '))
        {
            return null;
        }

        string digits = query.Replace(" ", string.Empty, StringComparison.Ordinal);
        return digits.Length == 9 && DomainSiren.Create(digits).IsSuccess ? digits : null;
    }

    private void ShowDirectAccess(string siren)
    {
        ClearSelection();
        ResetCards();
        _directSiren = siren;
        string title = $"Entreprise {DiffusionPresentation.FormatSiren(siren)}";
        DirectAccessTitle.Text = title;
        AutomationProperties.SetName(DirectAccess, $"{title} : ouvrir la fiche");
        DirectAccess.Visibility = Visibility.Visible;
        // L'app montre ce qu'elle a compris (doc 12 §7) ; annoncé, avec l'action proposée, au lecteur d'écran.
        ShowMessage(
            $"SIREN {DiffusionPresentation.FormatSiren(siren)} détecté — accès direct à la fiche avec le bouton "
            + "« Ouvrir la fiche ».");
    }

    private void OnDirectAccess(object sender, RoutedEventArgs e)
    {
        if (_directSiren is null)
        {
            return;
        }

        Detail.Siren = _directSiren;
        ListDetail.HasSelection = true;
        // Format réduit : le bouton activé vient d'être masqué avec la liste — le focus passe au retour (WCAG 2.4.3).
        ListDetail.FocusBackButton();
    }

    /// <summary>
    /// Retour à la liste (format réduit) : le bouton de retour, qui avait le focus, est masqué avec le détail. Le focus
    /// revient sur l'accès direct s'il est proposé, sinon sur le champ de recherche (WCAG 2.4.3, doc 06 §5.4).
    /// </summary>
    private void OnBackToList()
    {
        ClearSelection();
        Control target = DirectAccess.Visibility == Visibility.Visible ? DirectAccess : Query;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => target.Focus(FocusState.Programmatic));
    }

    private void OnResultTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not CompanySummaryCard tapped || !_cards.TryGetValue(tapped, out CompanySummaryResponse? company))
        {
            return;
        }

        foreach (CompanySummaryCard card in _cards.Keys)
        {
            card.Selected = card == tapped;
        }

        Detail.Siren = company.Siren;
        ListDetail.HasSelection = true;
    }

    // ── États (doc 12 §14) ───────────────────────────────────────────────

    private void ShowLoading()
    {
        ClearSelection();
        ResetCards();
        HideStatus();
        for (int i = 0; i < 3; i++)
        {
            Results.Children.Add(new CardSkeleton());
        }
    }

    private void ShowMessage(string message)
    {
        SetStatus(message, announceRepeat: false);
        RetryButton.Visibility = Visibility.Collapsed;
    }

    private void ShowError(string message)
    {
        ResetCards();
        SetStatus(message, announceRepeat: true);
        RetryButton.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Affiche un message d'état et l'annonce aux technologies d'assistance (région live « polite », WCAG 4.1.3), sans
    /// déplacer le focus ni interrompre la frappe (doc 12 §7). L'invite de repos n'est pas annoncée ; un message déjà
    /// affiché ne l'est à nouveau que si <paramref name="announceRepeat"/> (erreur qui persiste après « Réessayer »).
    /// </summary>
    private void SetStatus(string message, bool announceRepeat)
    {
        bool changed = StatusText.Visibility != Visibility.Visible || StatusText.Text != message;
        StatusText.Text = message;
        StatusText.Visibility = Visibility.Visible;
        if ((changed || announceRepeat) && message != IdleMessage)
        {
            (FrameworkElementAutomationPeer.FromElement(StatusText)
                ?? FrameworkElementAutomationPeer.CreatePeerForElement(StatusText))
                ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    private void HideStatus()
    {
        StatusText.Visibility = Visibility.Collapsed;
        RetryButton.Visibility = Visibility.Collapsed;
    }

    private void ResetCards()
    {
        Results.Children.Clear();
        _cards.Clear();
        _directSiren = null;
        DirectAccess.Visibility = Visibility.Collapsed;
    }

    private void ClearSelection()
    {
        foreach (CompanySummaryCard card in _cards.Keys)
        {
            card.Selected = false;
        }

        ListDetail.HasSelection = false;
    }
}
