using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Users;
using FluentAssertions;

namespace Atlas.Domain.UnitTests.Favorites;

public class FavoriteEventTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
    private static readonly Siren Siren = Siren.Create("000000018").Value;

    [Fact]
    public void Neutralize_replaces_title_and_summary_but_keeps_type_date_and_external_id()
    {
        FavoriteEvent favoriteEvent = FavoriteEvent.Record(
            UserId.New(),
            Siren,
            FavoriteEventType.BodaccPublished,
            "BODACC : Vente — ZZSENTINELLE ZZPRENOM",
            "Commerçant : ZZSENTINELLE ZZPRENOM, Lyon",
            Now,
            externalId: "A202600001");

        bool changed = favoriteEvent.Neutralize("BODACC : Vente — 000000018", null);

        changed.Should().BeTrue();
        favoriteEvent.Title.Should().Be("BODACC : Vente — 000000018");
        favoriteEvent.Summary.Should().BeNull();
        favoriteEvent.Type.Should().Be(FavoriteEventType.BodaccPublished);
        favoriteEvent.OccurredAt.Should().Be(Now);
        favoriteEvent.ExternalId.Should().Be("A202600001");
    }

    [Fact]
    public void Neutralize_is_idempotent()
    {
        FavoriteEvent favoriteEvent = FavoriteEvent.Record(
            UserId.New(), Siren, FavoriteEventType.RneChanged, "Mise à jour de ZZSENTINELLE", "Champ modifié : NafCode.", Now);

        favoriteEvent.Neutralize("Mise à jour de 000000018", "Champ modifié : NafCode.").Should().BeTrue();
        favoriteEvent.Neutralize(" Mise à jour de 000000018 ", "Champ modifié : NafCode.").Should().BeFalse();
        favoriteEvent.Title.Should().Be("Mise à jour de 000000018");
        favoriteEvent.Summary.Should().Be("Champ modifié : NafCode.");
    }

    [Fact]
    public void Neutralize_requires_a_title()
    {
        FavoriteEvent favoriteEvent = FavoriteEvent.Record(
            UserId.New(), Siren, FavoriteEventType.RneChanged, "Mise à jour de 000000018", null, Now);

        Action neutralize = () => favoriteEvent.Neutralize("  ", null);

        neutralize.Should().Throw<ArgumentException>();
    }
}
