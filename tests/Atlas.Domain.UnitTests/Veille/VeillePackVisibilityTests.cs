using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using FluentAssertions;

namespace Atlas.Domain.UnitTests.Veille;

/// <summary>
/// Règle de visibilité des packs (F-042 / F-049) : <see cref="VeillePack.IsVisibleTo"/> et la garde des actions
/// d'auteur <see cref="VeillePack.EnsureAuthoredBy"/>. Un brouillon (Private) n'est visible que de son auteur ;
/// un pack désactivé ne l'est de personne.
/// </summary>
public sealed class VeillePackVisibilityTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly UserId Author = UserId.New();
    private static readonly UserId Other = UserId.New();

    private static VeillePack SystemPack() => VeillePack.Create("cabinet-pi", "Cabinet PI", "desc", Now).Value!;

    private static VeillePack Draft() => VeillePack.CreateUserPack(Author, "u-ma-veille", "Ma veille", "desc", Now).Value!;

    private static VeillePack Published()
    {
        VeillePack pack = Draft();
        pack.Publish();
        return pack;
    }

    [Fact]
    public void System_pack_is_visible_to_everyone_but_authored_by_nobody()
    {
        VeillePack pack = SystemPack();

        pack.IsVisibleTo(Author).Should().BeTrue();
        pack.IsVisibleTo(Other).Should().BeTrue();
        pack.IsAuthoredBy(Author).Should().BeFalse();
        pack.IsAuthoredBy(Other).Should().BeFalse();
    }

    [Fact]
    public void Private_draft_is_visible_to_its_author_only()
    {
        VeillePack pack = Draft();

        pack.IsVisibleTo(Author).Should().BeTrue();
        pack.IsVisibleTo(Other).Should().BeFalse("un brouillon n'est visible que de son auteur");
        pack.IsAuthoredBy(Author).Should().BeTrue();
        pack.IsAuthoredBy(Other).Should().BeFalse();
    }

    [Fact]
    public void Published_pack_is_visible_to_everyone()
    {
        VeillePack pack = Published();

        pack.IsVisibleTo(Author).Should().BeTrue();
        pack.IsVisibleTo(Other).Should().BeTrue();
    }

    [Fact]
    public void Unpublished_pack_becomes_invisible_to_others_again()
    {
        VeillePack pack = Published();

        pack.Unpublish();

        pack.IsVisibleTo(Other).Should().BeFalse("repasser en brouillon retire le pack aux autres utilisateurs");
        pack.IsVisibleTo(Author).Should().BeTrue();
    }

    [Fact]
    public void Inactive_pack_is_visible_to_nobody_even_its_author()
    {
        VeillePack system = SystemPack();
        VeillePack published = Published();
        VeillePack draft = Draft();

        system.Deactivate();
        published.Deactivate();
        draft.Deactivate();

        system.IsVisibleTo(Other).Should().BeFalse();
        published.IsVisibleTo(Other).Should().BeFalse();
        published.IsVisibleTo(Author).Should().BeFalse();
        draft.IsVisibleTo(Author).Should().BeFalse();
    }

    [Fact]
    public void EnsureAuthoredBy_succeeds_for_the_author()
    {
        Draft().EnsureAuthoredBy(Author).IsSuccess.Should().BeTrue();
        Published().EnsureAuthoredBy(Author).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public void EnsureAuthoredBy_is_forbidden_on_a_pack_visible_to_a_non_author()
    {
        Result onPublished = Published().EnsureAuthoredBy(Other);
        Result onSystem = SystemPack().EnsureAuthoredBy(Other);

        onPublished.Error.Should().Be(VeilleErrors.VeillePackForbidden, "l'existence d'un pack publié est publique");
        onSystem.Error.Should().Be(VeilleErrors.VeillePackForbidden);
    }

    [Fact]
    public void EnsureAuthoredBy_is_not_found_on_a_pack_invisible_to_a_non_author()
    {
        VeillePack inactivePublished = Published();
        inactivePublished.Deactivate();

        Result onDraft = Draft().EnsureAuthoredBy(Other);
        Result onInactive = inactivePublished.EnsureAuthoredBy(Other);

        onDraft.Error.Should().Be(VeilleErrors.VeillePackNotFound, "ne pas révéler l'existence du brouillon d'autrui");
        onInactive.Error.Should().Be(VeilleErrors.VeillePackNotFound);
    }
}
