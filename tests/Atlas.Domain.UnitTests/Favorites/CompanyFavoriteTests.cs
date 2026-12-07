using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Users;
using FluentAssertions;

namespace Atlas.Domain.UnitTests.Favorites;

public class CompanyFavoriteTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
    private static readonly Siren Siren = Siren.Create("552032534").Value;

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Mark_without_a_usable_name_keeps_no_name(string? name)
    {
        // Un nom vide n'est pas un nom validé : il ne doit jamais passer pour une dénomination diffusable.
        CompanyFavorite favorite = CompanyFavorite.Mark(UserId.New(), Siren, name, Now);

        favorite.NameSnapshot.Should().BeNull();
    }

    [Fact]
    public void Mark_trims_and_truncates_the_name()
    {
        string longName = "  " + new string('A', CompanyFavorite.MaxNameSnapshotLength + 10) + "  ";

        CompanyFavorite favorite = CompanyFavorite.Mark(UserId.New(), Siren, longName, Now);

        favorite.NameSnapshot.Should().HaveLength(CompanyFavorite.MaxNameSnapshotLength).And.NotStartWith(" ");
    }

    [Fact]
    public void RefreshNameSnapshot_replaces_the_name_and_reports_the_change()
    {
        CompanyFavorite favorite = CompanyFavorite.Mark(UserId.New(), Siren, "RENAULT", Now);

        favorite.RefreshNameSnapshot("  RENAULT SAS ").Should().BeTrue();
        favorite.NameSnapshot.Should().Be("RENAULT SAS");
    }

    [Fact]
    public void RefreshNameSnapshot_with_null_withdraws_the_name()
    {
        // Entité devenue restreinte, ou non réévaluable : le nom conservé est retiré.
        CompanyFavorite favorite = CompanyFavorite.Mark(UserId.New(), Siren, "RENAULT", Now);

        favorite.RefreshNameSnapshot(null).Should().BeTrue();
        favorite.NameSnapshot.Should().BeNull();
    }

    [Theory]
    [InlineData("RENAULT", "RENAULT")]
    [InlineData("RENAULT", " RENAULT ")]
    [InlineData(null, null)]
    [InlineData(null, "  ")]
    public void RefreshNameSnapshot_reports_no_change_for_an_equivalent_name(string? current, string? refreshed)
    {
        CompanyFavorite favorite = CompanyFavorite.Mark(UserId.New(), Siren, current, Now);

        favorite.RefreshNameSnapshot(refreshed).Should().BeFalse();
        favorite.NameSnapshot.Should().Be(current);
    }
}
