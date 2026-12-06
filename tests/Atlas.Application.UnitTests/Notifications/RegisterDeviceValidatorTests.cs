using Atlas.Application.Notifications.RegisterDevice;
using Atlas.Domain.Notifications;
using FluentAssertions;

namespace Atlas.Application.UnitTests.Notifications;

public sealed class RegisterDeviceValidatorTests
{
    private readonly RegisterDeviceValidator _validator = new();

    [Fact]
    public void Valid_command_passes()
    {
        var command = new RegisterDeviceCommand(Guid.NewGuid(), "FcmAndroid", "token-abc", "iPhone de Morgan");

        _validator.Validate(command).IsValid.Should().BeTrue();
    }

    [Fact]
    public void Empty_token_fails()
    {
        var command = new RegisterDeviceCommand(Guid.NewGuid(), "FcmAndroid", "  ", null);

        _validator.Validate(command).IsValid.Should().BeFalse();
    }

    [Fact]
    public void Token_exceeding_max_length_fails()
    {
        // Audit Lot 4 — F1 : sans validator, ce token ferait lever DeviceRegistration.Register (→ 500).
        string oversized = new('a', DeviceRegistration.MaxTokenLength + 1);
        var command = new RegisterDeviceCommand(Guid.NewGuid(), "FcmAndroid", oversized, null);

        _validator.Validate(command).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data/iam/security-credentials/")]
    [InlineData("https://127.0.0.1/?token=AwYAAAB")]
    [InlineData("https://attacker.example/?token=AwYAAAB")]
    [InlineData("https://db5p.notify.windows.com.attacker.example/?token=AwYAAAB")]
    [InlineData("https://db5p.notify.windows.com:8443/?token=AwYAAAB")]
    // Hôtes Unicode pour lesquels Uri.IdnHost lève UriFormatException : la validation levait (500) au lieu d'échouer.
    [InlineData("https://a\u200Db.notify.windows.com/?token=AwYAAAB")]
    [InlineData("https://db5p.notify.windows.com\uFF0Fattacker.example/?token=AwYAAAB")]
    [InlineData("https://x.notify.windows\u2024com/?token=AwYAAAB")]
    public void Wns_channel_outside_the_wns_domain_fails_on_the_token(string channelUri)
    {
        // docs/17 §14 : le ChannelUri reçoit le jeton d'accès WNS du serveur ; hors notify.windows.com, c'est un SSRF.
        var command = new RegisterDeviceCommand(Guid.NewGuid(), "WindowsWns", channelUri, "PC");

        FluentValidation.Results.ValidationResult result = _validator.Validate(command);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle(error => error.PropertyName == nameof(RegisterDeviceCommand.Token))
            .Which.ErrorMessage.Should().Contain(DeviceRegistration.WnsChannelDomain);
    }

    [Fact]
    public void Wns_channel_of_the_wns_domain_passes_even_with_surrounding_spaces()
    {
        var command = new RegisterDeviceCommand(
            Guid.NewGuid(), "windowswns", "  https://wns2-by3p.notify.windows.com/w/?token=AwYAAAB  ", "PC");

        _validator.Validate(command).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("ApnsIos", "../../../3/device/x")]
    [InlineData("ApnsIos", "tok-ios")]
    [InlineData("MacOsApns", "6f1c0a3e?x=1")]
    public void Non_hexadecimal_apns_token_fails_on_the_token(string platform, string token)
    {
        var command = new RegisterDeviceCommand(Guid.NewGuid(), platform, token, null);

        FluentValidation.Results.ValidationResult result = _validator.Validate(command);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle(error => error.PropertyName == nameof(RegisterDeviceCommand.Token));
    }

    [Theory]
    [InlineData("ApnsIos")]
    [InlineData("MacOsApns")]
    public void Hexadecimal_apns_token_passes(string platform)
    {
        var command = new RegisterDeviceCommand(
            Guid.NewGuid(), platform, "6f1c0a3e9b2d4f8a7c5e1b3d9f2a4c6e8b0d2f4a6c8e0b2d4f6a8c0e2b4d6f8a", null);

        _validator.Validate(command).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("BlackBerry")]
    [InlineData("42")]
    [InlineData("3")] // valeur numérique : pas un nom de plateforme
    [InlineData("FcmAndroid, ApnsIos")]
    public void Unknown_platform_is_left_to_the_handler(string platform)
    {
        // La forme du token dépend de la plateforme : inconnue, le handler répond devices.invalid_platform.
        var command = new RegisterDeviceCommand(Guid.NewGuid(), platform, "https://attacker.example/", null);

        _validator.Validate(command).IsValid.Should().BeTrue();
    }

    [Fact]
    public void Label_exceeding_max_length_fails()
    {
        string oversizedLabel = new('x', DeviceRegistration.MaxLabelLength + 1);
        var command = new RegisterDeviceCommand(Guid.NewGuid(), "FcmAndroid", "token-abc", oversizedLabel);

        _validator.Validate(command).IsValid.Should().BeFalse();
    }
}
