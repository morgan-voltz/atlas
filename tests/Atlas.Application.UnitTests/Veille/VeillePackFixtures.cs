using Atlas.Domain.Users;
using Atlas.Domain.Veille;

namespace Atlas.Application.UnitTests.Veille;

/// <summary>
/// Cas de visibilité d'un pack du point de vue d'un appelant (F-042 / F-049). Chaque handler qui lit un pack
/// pour le compte d'un utilisateur doit les traiter conformément à <see cref="VeillePack.IsVisibleTo"/>.
/// </summary>
public enum PackAccessCase
{
    /// <summary>Pack système actif (F-042) : visible de tous.</summary>
    System,

    /// <summary>Pack publié (Public) par un autre utilisateur : visible de tous.</summary>
    PublicOfOther,

    /// <summary>Brouillon (Private) dont l'appelant est l'auteur : visible de lui seul.</summary>
    OwnPrivate,

    /// <summary>Brouillon (Private) d'un autre utilisateur : invisible, traité comme inexistant.</summary>
    PrivateOfOther,

    /// <summary>Pack système désactivé : invisible.</summary>
    InactiveSystem,

    /// <summary>Pack publié par un autre utilisateur puis désactivé : invisible.</summary>
    InactivePublicOfOther,
}

internal static class VeillePackFixtures
{
    public static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Construit le pack correspondant à <paramref name="accessCase"/> tel que vu par <paramref name="caller"/>. Un pack
    /// utilisateur reçoit le code <c>u-{code}</c> (espace de noms imposé par le domaine) ; les tests l'adressent par
    /// <paramref name="code"/> via le substitut du repository.
    /// </summary>
    public static VeillePack Build(PackAccessCase accessCase, UserId caller, string code = "pack", int sourceCount = 2)
    {
        string userCode = VeillePack.UserCodePrefix + code;
        VeillePack pack = accessCase switch
        {
            PackAccessCase.System or PackAccessCase.InactiveSystem =>
                VeillePack.Create(code, "Pack système", "desc", Now).Value!,
            PackAccessCase.OwnPrivate =>
                VeillePack.CreateUserPack(caller, userCode, "Mon brouillon", "desc", Now).Value!,
            _ => VeillePack.CreateUserPack(UserId.New(), userCode, "Pack d'un autre utilisateur", "desc", Now).Value!,
        };

        if (accessCase is PackAccessCase.PublicOfOther or PackAccessCase.InactivePublicOfOther)
        {
            pack.Publish();
        }

        if (accessCase is PackAccessCase.InactiveSystem or PackAccessCase.InactivePublicOfOther)
        {
            pack.Deactivate();
        }

        pack.SetSources(Enumerable.Range(0, sourceCount).Select(_ => FeedSourceId.New()).ToList());
        return pack;
    }
}
