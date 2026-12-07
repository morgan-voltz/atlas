using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Users;
using FluentAssertions;

namespace Atlas.Domain.UnitTests.Favorites;

/// <summary>Cliché F-019 et identité retenue d'une entreprise en diffusion restreinte (doc 04 §12.5).</summary>
public class CompanyFavoriteSnapshotTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
    private static readonly Siren Siren = Siren.Create("000000018").Value;

    private static readonly CompanyFavoriteSnapshotValues Full = CompanyFavoriteSnapshotValues.Complete(
        "ZZSENTINELLE", "1000", "4322A", "12 RUE ZZRUE", [new Dirigeant("ZZDIRIGEANT", "Gérant")]);

    private static readonly CompanyFavoriteSnapshotValues Withheld =
        CompanyFavoriteSnapshotValues.WithIdentityWithheld("1000", "4322A");

    [Fact]
    public void A_withheld_capture_stores_no_identity()
    {
        CompanyFavoriteSnapshot snapshot = CompanyFavoriteSnapshot.Capture(UserId.New(), Siren, Withheld, Now);

        snapshot.IdentityWithheld.Should().BeTrue();
        snapshot.Denomination.Should().BeNull();
        snapshot.AdresseLine.Should().BeNull();
        snapshot.DirigeantsHash.Should().BeEmpty();
        snapshot.FormeJuridique.Should().Be("1000");
        snapshot.NafCode.Should().Be("4322A");
        snapshot.EvaluatedAt.Should().Be(Now);
    }

    [Fact]
    public void A_full_capture_stores_the_identity()
    {
        CompanyFavoriteSnapshot snapshot = CompanyFavoriteSnapshot.Capture(UserId.New(), Siren, Full, Now);

        snapshot.IdentityWithheld.Should().BeFalse();
        snapshot.Denomination.Should().Be("ZZSENTINELLE");
        snapshot.AdresseLine.Should().Be("12 RUE ZZRUE");
        snapshot.DirigeantsHash.Should().HaveLength(64);
    }

    [Fact]
    public void Identity_is_never_compared_when_withheld_on_either_side()
    {
        CompanyFavoriteSnapshot withheld = CompanyFavoriteSnapshot.Capture(UserId.New(), Siren, Withheld, Now);
        CompanyFavoriteSnapshot full = CompanyFavoriteSnapshot.Capture(UserId.New(), Siren, Full, Now);

        // Restreinte → diffusible, et l'inverse : la disponibilité de l'identité n'est pas une évolution de l'entreprise.
        withheld.DiffWith(Full).Should().BeEmpty();
        full.DiffWith(Withheld).Should().BeEmpty();
        withheld.RequiresRecapture(Full, []).Should().BeTrue();
        full.RequiresRecapture(Withheld, []).Should().BeTrue();
    }

    [Fact]
    public void Legal_form_and_activity_are_compared_even_when_identity_is_withheld()
    {
        CompanyFavoriteSnapshot withheld = CompanyFavoriteSnapshot.Capture(UserId.New(), Siren, Withheld, Now);

        IReadOnlyList<CompanyFavoriteChange> changes =
            withheld.DiffWith(CompanyFavoriteSnapshotValues.WithIdentityWithheld("1000", "4321A"));

        changes.Should().ContainSingle().Which.Should().Be(new CompanyFavoriteChange("NafCode", "4322A", "4321A"));
    }

    [Fact]
    public void Identity_changes_are_compared_between_two_full_snapshots()
    {
        CompanyFavoriteSnapshot full = CompanyFavoriteSnapshot.Capture(UserId.New(), Siren, Full, Now);
        CompanyFavoriteSnapshotValues renamed = CompanyFavoriteSnapshotValues.Complete(
            "ZZAUTRE", "1000", "4322A", "12 RUE ZZRUE", [new Dirigeant("ZZDIRIGEANT", "Gérant")]);

        full.DiffWith(renamed).Should().ContainSingle()
            .Which.Should().Be(new CompanyFavoriteChange("Denomination", "ZZSENTINELLE", "ZZAUTRE"));
        full.DiffWith(Full).Should().BeEmpty();
        full.RequiresRecapture(Full, []).Should().BeFalse();
    }

    [Fact]
    public void WithholdIdentity_clears_the_identity_once_and_keeps_the_rest()
    {
        CompanyFavoriteSnapshot snapshot = CompanyFavoriteSnapshot.Capture(UserId.New(), Siren, Full, Now);

        snapshot.WithholdIdentity().Should().BeTrue();
        snapshot.WithholdIdentity().Should().BeFalse();
        snapshot.IdentityWithheld.Should().BeTrue();
        snapshot.Denomination.Should().BeNull();
        snapshot.AdresseLine.Should().BeNull();
        snapshot.DirigeantsHash.Should().BeEmpty();
        snapshot.NafCode.Should().Be("4322A");
    }

    [Fact]
    public void ConfirmEvaluated_moves_only_the_evaluation_date()
    {
        CompanyFavoriteSnapshot snapshot = CompanyFavoriteSnapshot.Capture(UserId.New(), Siren, Full, Now.AddDays(-3));

        snapshot.ConfirmEvaluated(Now);

        snapshot.EvaluatedAt.Should().Be(Now);
        snapshot.CapturedAt.Should().Be(Now.AddDays(-3));
    }
}
