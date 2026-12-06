using Atlas.Application.Favorites.AddTrademarkFavorite;
using Atlas.Domain.Favorites;
using FluentAssertions;

namespace Atlas.Application.UnitTests.Favorites;

public sealed class AddTrademarkFavoriteValidatorTests
{
    private readonly AddTrademarkFavoriteValidator _validator = new();

    [Fact]
    public void Deposit_number_at_the_column_size_passes()
    {
        string longest = new('4', TrademarkFavorite.MaxDepositNumberLength);

        _validator.Validate(new AddTrademarkFavoriteCommand(Guid.NewGuid(), longest, "Atlas")).IsValid
            .Should().BeTrue();
    }

    [Fact]
    public void Deposit_number_longer_than_the_column_fails()
    {
        // Sans validator, PostgreSQL refusait l'insertion (varchar(64), SQLSTATE 22001) → 500.
        string oversized = new('4', TrademarkFavorite.MaxDepositNumberLength + 1);

        _validator.Validate(new AddTrademarkFavoriteCommand(Guid.NewGuid(), oversized, "Atlas")).IsValid
            .Should().BeFalse();
    }

    [Fact]
    public void Length_is_measured_after_trimming_like_the_stored_value()
    {
        string padded = $"  {new string('4', TrademarkFavorite.MaxDepositNumberLength)}  ";

        _validator.Validate(new AddTrademarkFavoriteCommand(Guid.NewGuid(), padded, "Atlas")).IsValid
            .Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void Blank_deposit_number_is_left_to_the_handler(string? depositNumber)
    {
        // Le handler le signale par favorites.invalid_deposit_number (contrat inchangé).
        _validator.Validate(new AddTrademarkFavoriteCommand(Guid.NewGuid(), depositNumber!, null)).IsValid
            .Should().BeTrue();
    }
}
