using Atlas.Domain.Notifications;
using FluentValidation;

namespace Atlas.Application.Notifications.RegisterDevice;

/// <summary>
/// Validation des entrées d'enregistrement device (audit Lot 4 — F1). Borne explicitement les longueurs
/// pour répondre par un 400 (ValidationError) plutôt que de laisser <see cref="DeviceRegistration.Register"/>
/// lever une <see cref="System.ArgumentException"/> (qui produirait un 500) sur un token surdimensionné.
/// Vérifie aussi la forme du token selon la plateforme (<c>docs/17</c> §14) : un ChannelUri WNS hors du domaine
/// <c>notify.windows.com</c> recevrait le jeton d'accès WNS du serveur (SSRF), un token APNs non hexadécimal
/// réécrirait l'URL de l'envoi à Apple.
/// </summary>
internal sealed class RegisterDeviceValidator : AbstractValidator<RegisterDeviceCommand>
{
    public RegisterDeviceValidator()
    {
        RuleFor(command => command.Platform)
            .NotEmpty().WithMessage("La plateforme est requise.");

        RuleFor(command => command.Token)
            .Cascade(CascadeMode.Stop)
            .NotEmpty().WithMessage("Le token push est requis.")
            .MaximumLength(DeviceRegistration.MaxTokenLength)
                .WithMessage($"Le token push dépasse {DeviceRegistration.MaxTokenLength} caractères.")
            // Plateforme inconnue : pas de règle de forme ici, le handler répond devices.invalid_platform.
            .Must((command, token) => !DevicePlatformParser.TryParse(command.Platform, out DevicePlatform platform)
                || DeviceRegistration.IsWellFormedToken(platform, token.Trim()))
                .WithMessage(command => MalformedTokenMessage(command.Platform));

        RuleFor(command => command.Label)
            .MaximumLength(DeviceRegistration.MaxLabelLength)
                .WithMessage($"L'étiquette dépasse {DeviceRegistration.MaxLabelLength} caractères.")
            .When(command => command.Label is not null);
    }

    private static string MalformedTokenMessage(string? platformValue)
    {
        if (!DevicePlatformParser.TryParse(platformValue, out DevicePlatform platform))
        {
            return "Le token push n'a pas la forme attendue pour cette plateforme.";
        }

        return platform switch
        {
            DevicePlatform.WindowsWns =>
                "Le token d'un appareil WindowsWns est son ChannelUri WNS : une URL https du domaine "
                + $"{DeviceRegistration.WnsChannelDomain} (port par défaut, sans identifiants ni fragment).",
            DevicePlatform.ApnsIos or DevicePlatform.MacOsApns =>
                $"Le token d'un appareil {platform} est le token APNs en hexadécimal "
                + $"(nombre pair de chiffres, {DeviceRegistration.MaxApnsTokenLength} au plus).",
            _ => "Le token push n'a pas la forme attendue pour cette plateforme.",
        };
    }
}
