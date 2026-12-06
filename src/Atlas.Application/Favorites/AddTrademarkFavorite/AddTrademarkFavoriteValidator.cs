using Atlas.Domain.Favorites;
using FluentValidation;

namespace Atlas.Application.Favorites.AddTrademarkFavorite;

/// <summary>
/// Borne le numéro de dépôt à la taille de sa colonne (<see cref="TrademarkFavorite.MaxDepositNumberLength"/>) :
/// au-delà, PostgreSQL refusait l'insertion (valeur trop longue, SQLSTATE 22001) → 500 au lieu d'un 400. Même parade
/// que <c>RegisterDeviceValidator</c> (audit Lot 4 — F1). Le numéro vide reste signalé par le handler
/// (<c>favorites.invalid_deposit_number</c>).
/// </summary>
internal sealed class AddTrademarkFavoriteValidator : AbstractValidator<AddTrademarkFavoriteCommand>
{
    public AddTrademarkFavoriteValidator()
    {
        // Mesuré après trim, comme la valeur enregistrée par le handler.
        RuleFor(command => command.DepositNumber)
            .Must(depositNumber => depositNumber is null
                || depositNumber.Trim().Length <= TrademarkFavorite.MaxDepositNumberLength)
            .WithMessage($"Le numéro de dépôt dépasse {TrademarkFavorite.MaxDepositNumberLength} caractères.");
    }
}
