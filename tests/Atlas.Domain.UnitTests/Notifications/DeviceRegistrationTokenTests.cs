using Atlas.Domain.Notifications;
using Atlas.Domain.Users;
using FluentAssertions;

namespace Atlas.Domain.UnitTests.Notifications;

/// <summary>
/// Forme des tokens push selon la plateforme (F-020, <c>docs/17</c> §14) : le serveur adresse l'envoi avec le token
/// (URL WNS, chemin APNs) en y joignant ses propres identifiants de service push.
/// </summary>
public sealed class DeviceRegistrationTokenTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private const string ApnsToken = "6f1c0a3e9b2d4f8a7c5e1b3d9f2a4c6e8b0d2f4a6c8e0b2d4f6a8c0e2b4d6f8a";

    [Theory]
    [InlineData("https://db5p.notify.windows.com/?token=AwYAAAB%2fQAhYEiAESPob")]
    [InlineData("https://wns2-by3p.notify.windows.com/w/?token=AwYAAABa5cJ3")]
    [InlineData("https://cloud.notify.windows.com/?token=AQE%bU%2fSjZOCvRjjpILow%3d%3d")]
    [InlineData("https://dm3p.notify.windows.com:443/?token=AwYAAAB")]
    [InlineData("HTTPS://DB5P.NOTIFY.WINDOWS.COM/?token=AwYAAAB")]
    [InlineData("https://notify.windows.com/?token=AwYAAAB")]
    public void A_channel_uri_of_the_wns_domain_is_a_wns_token(string channelUri)
    {
        DeviceRegistration.IsWellFormedToken(DevicePlatform.WindowsWns, channelUri).Should().BeTrue();
        DeviceRegistration.TryParseWnsChannelUri(channelUri, out Uri? parsed).Should().BeTrue();
        parsed!.IdnHost.Should().EndWith(DeviceRegistration.WnsChannelDomain);
    }

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data/iam/security-credentials/")] // métadonnées cloud
    [InlineData("https://169.254.169.254/latest/meta-data/")]
    [InlineData("https://127.0.0.1/?token=AwYAAAB")] // loopback
    [InlineData("https://[::1]/?token=AwYAAAB")]
    [InlineData("https://[fd00::1]/?token=AwYAAAB")]
    [InlineData("https://10.0.0.12/?token=AwYAAAB")] // réseau privé
    [InlineData("https://2130706433/?token=AwYAAAB")] // 127.0.0.1 en décimal
    [InlineData("https://localhost/?token=AwYAAAB")]
    [InlineData("https://atlas-postgres/?token=AwYAAAB")] // nom interne
    [InlineData("https://wns.example.com/?token=AwYAAAB")] // domaine tiers
    [InlineData("https://db5p.notify.windows.com.attacker.example/?token=AwYAAAB")] // suffixe piégé
    [InlineData("https://attackernotify.windows.com/?token=AwYAAAB")] // libellé non entier
    [InlineData("https://notify.windows.com.attacker.example/?token=AwYAAAB")]
    [InlineData("https://db5p.notify.windows.com@attacker.example/?token=AwYAAAB")] // userinfo : hôte réel = attaquant
    [InlineData("https://user:secret@db5p.notify.windows.com/?token=AwYAAAB")] // identifiants
    [InlineData(@"https://db5p.notify.windows.com\@attacker.example/?token=AwYAAAB")] // « \ » dans l'autorité
    [InlineData(@"https://attacker.example\.notify.windows.com/?token=AwYAAAB")]
    [InlineData("https://attacker.example#.notify.windows.com")]
    [InlineData("https://attacker.example?.notify.windows.com")]
    [InlineData("https://db5p.notify.windows.com/?token=AwYAAAB#fragment")]
    [InlineData("https://db5p.notify.windows.com./?token=AwYAAAB")] // point final
    [InlineData("https://db5p.nоtify.windows.com/?token=AwYAAAB")] // « о » cyrillique (homographe IDN)
    [InlineData("http://db5p.notify.windows.com/?token=AwYAAAB")] // pas https
    [InlineData("https://db5p.notify.windows.com:8443/?token=AwYAAAB")] // port exotique
    [InlineData("wss://db5p.notify.windows.com/?token=AwYAAAB")]
    [InlineData("file:///etc/passwd")]
    [InlineData("/3/device/relative")]
    [InlineData("not-a-uri")]
    [InlineData(" ")]
    [InlineData("")]
    [InlineData(null)]
    public void Anything_else_is_not_a_wns_token(string? channelUri)
    {
        DeviceRegistration.IsWellFormedToken(DevicePlatform.WindowsWns, channelUri).Should().BeFalse();
        DeviceRegistration.TryParseWnsChannelUri(channelUri, out Uri? parsed).Should().BeFalse();
        parsed.Should().BeNull();
    }

    [Fact]
    public void The_uri_returned_is_the_one_checked_and_the_one_to_send_to()
    {
        // L'appelant envoie à l'Uri rendue, sans relire la chaîne : pas de divergence entre deux analyses de l'URL.
        DeviceRegistration.TryParseWnsChannelUri("HTTPS://DB5P.Notify.Windows.COM/?token=AwYAAAB", out Uri? parsed)
            .Should().BeTrue();

        parsed!.AbsoluteUri.Should().Be("https://db5p.notify.windows.com/?token=AwYAAAB");
        DeviceRegistration.IsWnsChannelUri(parsed).Should().BeTrue();
    }

    [Theory]
    [InlineData(ApnsToken)]
    [InlineData("6F1C0A3E9B2D4F8A7C5E1B3D9F2A4C6E8B0D2F4A6C8E0B2D4F6A8C0E2B4D6F8A")]
    [InlineData("0a1b")]
    public void A_hexadecimal_token_is_an_apns_token(string token)
    {
        DeviceRegistration.IsWellFormedToken(DevicePlatform.ApnsIos, token).Should().BeTrue();
        DeviceRegistration.IsWellFormedToken(DevicePlatform.MacOsApns, token).Should().BeTrue();
    }

    [Theory]
    [InlineData("../../../3/device/x")]
    [InlineData("abc/def")]
    [InlineData(ApnsToken + "?x=1")]
    [InlineData(ApnsToken + "#x")]
    [InlineData("6f1c0a3e%2f")]
    [InlineData("tok-ios")]
    [InlineData("0x6f1c")]
    [InlineData("6f1")] // nombre impair de chiffres
    [InlineData("")]
    [InlineData(null)]
    public void Anything_else_is_not_an_apns_token(string? token)
    {
        DeviceRegistration.IsApnsDeviceToken(token).Should().BeFalse();
        DeviceRegistration.IsWellFormedToken(DevicePlatform.ApnsIos, token).Should().BeFalse();
        DeviceRegistration.IsWellFormedToken(DevicePlatform.MacOsApns, token).Should().BeFalse();
    }

    [Fact]
    public void An_apns_token_is_bounded_to_one_hundred_bytes()
    {
        DeviceRegistration.IsApnsDeviceToken(new string('a', DeviceRegistration.MaxApnsTokenLength)).Should().BeTrue();
        DeviceRegistration.IsApnsDeviceToken(new string('a', DeviceRegistration.MaxApnsTokenLength + 2))
            .Should().BeFalse();
    }

    [Fact]
    public void An_fcm_token_is_opaque_since_it_travels_in_the_json_body()
    {
        DeviceRegistration.IsWellFormedToken(DevicePlatform.FcmAndroid, "cXyz:APA91bH-opaque_token/with+chars")
            .Should().BeTrue();
        DeviceRegistration.IsWellFormedToken(DevicePlatform.FcmAndroid, " ").Should().BeFalse();
        DeviceRegistration.IsWellFormedToken(
            DevicePlatform.FcmAndroid, new string('x', DeviceRegistration.MaxTokenLength + 1)).Should().BeFalse();
    }

    [Fact]
    public void An_undefined_platform_accepts_no_token()
    {
        DeviceRegistration.IsWellFormedToken((DevicePlatform)42, ApnsToken).Should().BeFalse();
    }

    [Theory]
    [InlineData(DevicePlatform.WindowsWns, "http://169.254.169.254/latest/meta-data/?token=secret-legacy")]
    [InlineData(DevicePlatform.ApnsIos, "../../secret-legacy")]
    [InlineData(DevicePlatform.MacOsApns, "secret-legacy")]
    public void Register_refuses_a_malformed_token_without_echoing_it(DevicePlatform platform, string token)
    {
        Action register = () => DeviceRegistration.Register(UserId.New(), platform, token, "Appareil", Now);

        register.Should().Throw<ArgumentException>()
            .Which.Message.Should().NotContain("secret-legacy", "le message d'exception finit dans les journaux");
    }

    [Fact]
    public void Register_keeps_the_normalized_token_of_a_valid_registration()
    {
        DeviceRegistration wns = DeviceRegistration.Register(
            UserId.New(), DevicePlatform.WindowsWns, "  https://db5p.notify.windows.com/?token=AwYAAAB  ", null, Now);
        DeviceRegistration apns = DeviceRegistration.Register(UserId.New(), DevicePlatform.ApnsIos, ApnsToken, null, Now);

        wns.Token.Should().Be("https://db5p.notify.windows.com/?token=AwYAAAB");
        apns.Token.Should().Be(ApnsToken);
    }
}
