using Atlas.Domain.Common;
using Atlas.Domain.Users;
using Atlas.Shared.Result;

namespace Atlas.Domain.Veille;

/// <summary>
/// Pack de veille : référence un ensemble de <see cref="FeedSource"/> partagées via des
/// <see cref="VeillePackItem"/>. Cf. doc 08 §9.4. Deux origines possibles :
/// <list type="bullet">
/// <item>**Système** (F-042) — pré-curé par l'équipe, <see cref="AuthorUserId"/> null, visibilité <c>System</c>.</item>
/// <item>**Utilisateur** (F-049 marketplace) — créé par un user, brouillon (<c>Private</c>) puis publiable au catalogue communautaire (<c>Public</c>).</item>
/// </list>
/// </summary>
public sealed class VeillePack : Entity<VeillePackId>
{
    public const int MaxCodeLength = 64;
    public const int MaxNameLength = 200;
    public const int MaxDescriptionLength = 1000;

    /// <summary>
    /// Préfixe de l'<b>espace de noms des packs utilisateurs</b> (F-049) : le code d'un pack créé par un utilisateur
    /// commence par <c>u-</c>, celui d'un pack système (F-042) jamais. Les deux ensembles de codes sont ainsi
    /// disjoints par construction : un utilisateur ne peut pas prendre le code d'un pack du catalogue, actuel ou futur.
    /// </summary>
    public const string UserCodePrefix = "u-";

    private readonly List<VeillePackItem> _items = [];

    private VeillePack()
        : base(default)
    {
        // Constructeur de réhydratation EF Core.
    }

    private VeillePack(
        VeillePackId id,
        string code,
        string name,
        string description,
        int version,
        UserId? authorUserId,
        VeillePackVisibility visibility,
        DateTimeOffset createdAt)
        : base(id)
    {
        Code = code;
        Name = name;
        Description = description;
        Version = version;
        AuthorUserId = authorUserId;
        Visibility = visibility;
        IsActive = true;
        CreatedAt = createdAt;
        LikesCount = 0;
    }

    /// <summary>
    /// Identifiant stable et lisible du pack (slug, cf. <see cref="IsWellFormedCode"/>), ex. <c>cabinet-pi</c> pour un
    /// pack système, <c>u-veille-brevets</c> pour un pack utilisateur (<see cref="UserCodePrefix"/>).
    /// </summary>
    public string Code { get; private set; } = null!;

    public string Name { get; private set; } = null!;

    public string Description { get; private set; } = null!;

    /// <summary>Version du pack, monotone croissante. Permet de signaler une mise à jour aux abonnés (re-sync).</summary>
    public int Version { get; private set; }

    /// <summary>Auteur du pack — null pour un pack système (F-042), renseigné pour un pack user (F-049).</summary>
    public UserId? AuthorUserId { get; private set; }

    /// <summary>Visibilité courante du pack (System / Private / Public).</summary>
    public VeillePackVisibility Visibility { get; private set; }

    public bool IsActive { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Compteur dénormalisé de likes communautaires (F-049), maintenu par <see cref="IncrementLikes"/> / <see cref="DecrementLikes"/>.</summary>
    public int LikesCount { get; private set; }

    public IReadOnlyCollection<VeillePackItem> Items => _items.AsReadOnly();

    public IReadOnlyCollection<FeedSourceId> SourceIds => _items.Select(item => item.SourceId).ToList();

    public bool IsSystemPack => Visibility == VeillePackVisibility.System;

    public bool IsUserPack => AuthorUserId.HasValue && !IsSystemPack;

    /// <summary>Vrai si <paramref name="userId"/> est l'auteur du pack. Toujours faux pour un pack système (sans auteur).</summary>
    public bool IsAuthoredBy(UserId userId) => AuthorUserId == userId;

    /// <summary>
    /// Règle de visibilité unique des packs (F-042 / F-049) : un pack est visible par <paramref name="viewer"/>
    /// s'il est actif <b>et</b> système, ou publié (<see cref="VeillePackVisibility.Public"/>), ou brouillon
    /// (<see cref="VeillePackVisibility.Private"/>) dont <paramref name="viewer"/> est l'auteur.
    /// Un pack non visible doit être traité comme <b>inexistant</b> (<see cref="VeilleErrors.VeillePackNotFound"/>) :
    /// même réponse qu'un code inconnu, pour ne pas révéler l'existence du brouillon d'un autre utilisateur.
    /// </summary>
    public bool IsVisibleTo(UserId viewer) =>
        IsActive && Visibility switch
        {
            VeillePackVisibility.System or VeillePackVisibility.Public => true,
            VeillePackVisibility.Private => IsAuthoredBy(viewer),
            _ => false,
        };

    /// <summary>
    /// Garde des actions réservées à l'auteur (publier / dépublier, F-049). Succès si <paramref name="userId"/> est
    /// l'auteur. Sinon : <see cref="VeilleErrors.VeillePackForbidden"/> si le pack lui est visible (pack système, ou
    /// publié par un autre — son existence est publique), <see cref="VeilleErrors.VeillePackNotFound"/> s'il ne
    /// l'est pas (brouillon d'un autre utilisateur, pack désactivé) — pour ne pas révéler son existence.
    /// </summary>
    public Result EnsureAuthoredBy(UserId userId)
    {
        if (IsAuthoredBy(userId))
        {
            return Result.Ok();
        }

        return Result.Fail(IsVisibleTo(userId) ? VeilleErrors.VeillePackForbidden : VeilleErrors.VeillePackNotFound);
    }

    /// <summary>
    /// Normalisation unique des codes de pack : espaces de tête et de queue retirés, minuscules invariantes. Appliquée
    /// à la création et par tous les handlers qui retrouvent un pack par son code — un code créé reste donc adressable.
    /// Les règles de format portent sur la valeur normalisée.
    /// </summary>
    public static string NormalizeCode(string? code) => (code ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>
    /// Format sûr d'un code <b>normalisé</b> (cf. <see cref="NormalizeCode"/>) : 1 à <see cref="MaxCodeLength"/>
    /// caractères, segments de minuscules ASCII et de chiffres séparés par un tiret simple — ni tiret en tête ou en
    /// fin, ni tirets consécutifs. Un tel code s'insère tel quel dans un segment de route
    /// (<c>/veille/packs/{code}/…</c>) : ni <c>/</c>, ni espace, ni caractère à échapper.
    /// </summary>
    public static bool IsWellFormedCode(string? code)
    {
        if (string.IsNullOrEmpty(code) || code.Length > MaxCodeLength || code[0] == '-' || code[^1] == '-')
        {
            return false;
        }

        char previous = '\0';
        foreach (char current in code)
        {
            bool allowed = char.IsAsciiLetterLower(current)
                || char.IsAsciiDigit(current)
                || (current == '-' && previous != '-');
            if (!allowed)
            {
                return false;
            }

            previous = current;
        }

        return true;
    }

    /// <summary>Vrai si le code <b>normalisé</b> appartient à l'espace de noms des packs utilisateurs (<see cref="UserCodePrefix"/>).</summary>
    public static bool IsUserNamespaceCode(string? code) =>
        code is not null && code.StartsWith(UserCodePrefix, StringComparison.Ordinal);

    /// <summary>
    /// Crée un pack **système** (F-042) — pré-curé par l'équipe. Son code ne peut pas appartenir à l'espace de noms
    /// des packs utilisateurs (<see cref="UserCodePrefix"/>).
    /// </summary>
    public static Result<VeillePack> Create(string code, string name, string description, DateTimeOffset now) =>
        CreateInternal(code, name, description, authorUserId: null, VeillePackVisibility.System, now);

    /// <summary>
    /// Crée un pack **utilisateur** (F-049) en brouillon (<see cref="VeillePackVisibility.Private"/>). Son code doit
    /// appartenir à l'espace de noms des packs utilisateurs (<see cref="UserCodePrefix"/>).
    /// </summary>
    public static Result<VeillePack> CreateUserPack(
        UserId authorUserId,
        string code,
        string name,
        string description,
        DateTimeOffset now) =>
        CreateInternal(code, name, description, authorUserId, VeillePackVisibility.Private, now);

    private static Result<VeillePack> CreateInternal(
        string code,
        string name,
        string description,
        UserId? authorUserId,
        VeillePackVisibility visibility,
        DateTimeOffset now)
    {
        string normalizedCode = NormalizeCode(code);
        if (!IsWellFormedCode(normalizedCode))
        {
            return Result<VeillePack>.Fail(VeilleErrors.InvalidVeillePack(
                $"code requis : lettres sans accent (enregistrées en minuscules), chiffres et tirets simples "
                + $"(≤ {MaxCodeLength} caractères)."));
        }

        // Espaces de noms disjoints (F-049) : un pack utilisateur porte le préfixe « u- », un pack système jamais.
        bool isUserPack = visibility != VeillePackVisibility.System;
        if (isUserPack != IsUserNamespaceCode(normalizedCode))
        {
            return Result<VeillePack>.Fail(VeilleErrors.InvalidVeillePack(isUserPack
                ? $"le code d'un pack utilisateur doit commencer par « {UserCodePrefix} »."
                : $"le préfixe « {UserCodePrefix} » est réservé aux packs utilisateurs."));
        }

        string trimmedName = (name ?? string.Empty).Trim();
        if (trimmedName.Length is 0 or > MaxNameLength)
        {
            return Result<VeillePack>.Fail(VeilleErrors.InvalidVeillePack("nom requis (≤ 200 caractères)."));
        }

        string trimmedDescription = (description ?? string.Empty).Trim();
        if (trimmedDescription.Length > MaxDescriptionLength)
        {
            return Result<VeillePack>.Fail(VeilleErrors.InvalidVeillePack("description trop longue (≤ 1000 caractères)."));
        }

        return Result<VeillePack>.Ok(new VeillePack(
            VeillePackId.New(),
            normalizedCode,
            trimmedName,
            trimmedDescription,
            version: 1,
            authorUserId,
            visibility,
            now));
    }

    /// <summary>Remplace l'ensemble des sources du pack (dédupliqué).</summary>
    public void SetSources(IEnumerable<FeedSourceId> sourceIds)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);

        _items.Clear();
        foreach (FeedSourceId sourceId in sourceIds.Distinct())
        {
            _items.Add(new VeillePackItem(sourceId));
        }
    }

    public void BumpVersion() => Version++;

    public void Deactivate() => IsActive = false;

    /// <summary>Publie un pack utilisateur (Private → Public, F-049). Échec si pack système ou déjà publié.</summary>
    public Result Publish()
    {
        if (IsSystemPack)
        {
            return Result.Fail(VeilleErrors.VeillePackImmutable);
        }

        if (Visibility == VeillePackVisibility.Public)
        {
            return Result.Ok();
        }

        Visibility = VeillePackVisibility.Public;
        return Result.Ok();
    }

    /// <summary>Repasse un pack publié en brouillon (Public → Private, F-049). Échec si pack système.</summary>
    public Result Unpublish()
    {
        if (IsSystemPack)
        {
            return Result.Fail(VeilleErrors.VeillePackImmutable);
        }

        if (Visibility == VeillePackVisibility.Private)
        {
            return Result.Ok();
        }

        Visibility = VeillePackVisibility.Private;
        return Result.Ok();
    }

    /// <summary>Incrémente le compteur dénormalisé de likes (F-049). Appelé après ajout d'un <see cref="VeillePackLike"/>.</summary>
    public void IncrementLikes() => LikesCount += 1;

    /// <summary>Décrémente le compteur dénormalisé de likes (F-049). Plancher à 0 par sécurité.</summary>
    public void DecrementLikes() => LikesCount = Math.Max(0, LikesCount - 1);
}
