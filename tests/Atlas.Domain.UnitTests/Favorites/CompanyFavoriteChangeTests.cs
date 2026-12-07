using Atlas.Domain.Favorites;
using FluentAssertions;

namespace Atlas.Domain.UnitTests.Favorites;

public class CompanyFavoriteChangeTests
{
    [Fact]
    public void Withheld_change_names_the_field_without_any_value()
    {
        CompanyFavoriteChange change = CompanyFavoriteChange.Withheld("NafCode");

        change.Field.Should().Be("NafCode");
        change.OldValue.Should().BeNull();
        change.NewValue.Should().BeNull();
        change.ValuesWithheld.Should().BeTrue();
    }

    [Fact]
    public void A_regular_change_carries_its_values()
    {
        var change = new CompanyFavoriteChange("Denomination", "RENAULT", "RENAULT SAS");

        change.ValuesWithheld.Should().BeFalse();
    }
}
