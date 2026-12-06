using Atlas.Domain.Veille;
using FluentValidation;

namespace Atlas.Application.Veille.Marketplace.CreateUserVeillePack;

internal sealed class CreateUserVeillePackValidator : AbstractValidator<CreateUserVeillePackCommand>
{
    public CreateUserVeillePackValidator()
    {
        RuleFor(command => command.UserId).NotEmpty();

        // Le code est ensuite adressé tel quel dans les routes /veille/packs/{code}/… : son format est vérifié sur la
        // valeur normalisée (VeillePack.NormalizeCode : Trim + minuscules), celle que le handler stocke et que les
        // autres handlers recherchent. Mêmes règles que l'invariant du domaine (VeillePack.CreateUserPack).
        RuleFor(command => command.Code)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .Must(code => VeillePack.NormalizeCode(code).Length <= VeillePack.MaxCodeLength)
            .WithMessage($"Le code ne doit pas dépasser {VeillePack.MaxCodeLength} caractères.")
            .Must(code => VeillePack.IsWellFormedCode(VeillePack.NormalizeCode(code)))
            .WithMessage(
                "Le code ne peut contenir que des lettres sans accent (enregistrées en minuscules), des chiffres et "
                + "des tirets simples, sans tiret au début ni à la fin (ex. « u-veille-brevets »).")
            .Must(code => VeillePack.IsUserNamespaceCode(VeillePack.NormalizeCode(code)))
            .WithMessage(
                $"Le code d'un pack utilisateur doit commencer par « {VeillePack.UserCodePrefix} » : "
                + "les autres codes sont réservés au catalogue système.");

        RuleFor(command => command.Name)
            .NotEmpty()
            .MaximumLength(VeillePack.MaxNameLength);

        RuleFor(command => command.Description)
            .MaximumLength(VeillePack.MaxDescriptionLength);

        RuleFor(command => command.SubscriptionIds)
            .NotEmpty()
            .WithMessage("Au moins un abonnement doit être inclus dans le pack.");
    }
}
