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
    // Hôtes Unicode qu'Uri accepte mais pour lesquels Uri.IdnHost lève UriFormatException (constat de revue) :
    [InlineData("https://a\u200Db.notify.windows.com/?token=AwYAAAB")] // U+200D (ZWJ)
    [InlineData("https://db5p.notify.windows.com\uFF0Fattacker.example/?token=AwYAAAB")] // « ／ » pleine chasse
    [InlineData("https://evil.com\uFF0F.notify.windows.com/?token=AwYAAAB")]
    [InlineData("https://x.notify.windows\u2025com/?token=AwYAAAB")] // « ‥ »
    [InlineData("https://x.notify.windows\u2024com/?token=AwYAAAB")] // « ․ »
    [InlineData("https://x\uFFFD.notify.windows.com/?token=AwYAAAB")]
    [InlineData("https://x\uFF20.notify.windows.com/?token=AwYAAAB")] // « ＠ »
    [InlineData("https://\u0301x.notify.windows.com/?token=AwYAAAB")] // marque combinante en tête
    // Hôtes Unicode que la normalisation IDNA ramènerait sous notify.windows.com : refusés aussi (jamais émis par WNS).
    [InlineData("https://attacker.example\u3002notify.windows.com/?token=AwYAAAB")] // « 。 » séparateur de libellés
    [InlineData("https://\uFF44\uFF42\uFF15\uFF50.notify.windows.com/?token=AwYAAAB")] // « ｄｂ５ｐ » pleine chasse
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

    [Theory]
    [InlineData("https://a\u200Db.notify.windows.com/?token=AwYAAAB")]
    [InlineData("https://db5p.notify.windows.com\uFF0Fattacker.example/?token=AwYAAAB")]
    [InlineData("https://x.notify.windows\u2025com/?token=AwYAAAB")]
    public void The_wns_rule_answers_no_instead_of_throwing_on_a_host_that_idna_rejects(string channelUri)
    {
        // Uri accepte ces hôtes, mais Uri.IdnHost lève UriFormatException : lue sans précaution, la règle faisait
        // répondre 500 à POST /devices (validateur) et bloquait toute la diffusion WNS d'un compte portant une telle
        // ligne (pré-contrôle du dispatcher, hors de son catch par appareil).
        Uri.TryCreate(channelUri, UriKind.Absolute, out Uri? uri).Should().BeTrue();
        Action idnHost = () => _ = uri!.IdnHost;
        idnHost.Should().Throw<UriFormatException>("c'est le piège que la règle doit éviter");

        DeviceRegistration.IsWnsChannelUri(uri!).Should().BeFalse();
        DeviceRegistration.IsWellFormedToken(DevicePlatform.WindowsWns, channelUri).Should().BeFalse();
    }

    [Fact]
    public void The_wns_rule_never_throws_and_only_accepts_ascii_hosts_of_the_wns_domain()
    {
        // Énumération systématique (déterministe) d'hôtes composés de fragments d'URL et de caractères piégés — séparateurs
        // et signes Unicode, homographes, caractères refusés par IDNA. Avant correctif : UriFormatException sur une part
        // de ces compositions (Uri.IdnHost).
        string[] pieces =
        [
            "db5p", "notify", "windows", "com", "attacker", "xn--", ".", "-", "@", ":", "443", "/", "\\", "?", "#", "%2e",
            "[", "]", " ", "\u200D", "\uFFFD", "\u2024", "\u2025", "\u2488", "\uFF0F", "\uFE6B", "\uFF20", "\u33C7",
            "\u0301", "\u3002", "\uFF0E", "\uFF61", "\u0131", "\u0130", "\u212A", "\u043E", "\u00DF", "\uFB01", "\uFF44",
            "\u2028",
        ];
        string[] tails = [".notify.windows.com", "notify.windows.com", string.Empty];
        var failures = new List<string>();
        int accepted = 0;

        foreach (string first in pieces)
        {
            foreach (string second in pieces)
            {
                foreach (string third in pieces)
                {
                    foreach (string tail in tails)
                    {
                        string candidate = $"https://{first}{second}{third}{tail}/?token=AwYAAAB";
                        try
                        {
                            if (!DeviceRegistration.TryParseWnsChannelUri(candidate, out Uri? channelUri))
                            {
                                continue;
                            }

                            accepted++;
                            string host = channelUri.Host;
                            if (!System.Text.Ascii.IsValid(host)
                                || channelUri.IdnHost != host
                                || !(host == DeviceRegistration.WnsChannelDomain
                                    || host.EndsWith("." + DeviceRegistration.WnsChannelDomain, StringComparison.Ordinal)))
                            {
                                failures.Add($"accepté à tort : {Escape(candidate)}");
                            }
                        }
                        catch (Exception exception)
                        {
                            failures.Add($"{exception.GetType().Name} : {Escape(candidate)}");
                        }
                    }
                }
            }
        }

        failures.Should().BeEmpty("la règle répond oui ou non, jamais par une exception ({0} cas en échec)", failures.Count);
        accepted.Should().BeGreaterThan(0, "l'énumération contient des ChannelUri valides (db5p.notify.windows.com…)");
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

    [Fact]
    public void Register_refuses_a_channel_uri_whose_host_idna_rejects_with_an_argument_exception()
    {
        // Invariant du domaine : la même règle totale (ArgumentException attendue de Register, jamais UriFormatException).
        Action register = () => DeviceRegistration.Register(
            UserId.New(), DevicePlatform.WindowsWns, "https://a\u200Db.notify.windows.com/?token=AwYAAAB", null, Now);

        register.Should().Throw<ArgumentException>();
    }

    /// <summary>Rend lisibles dans un message d'échec les caractères non ASCII (<c>\uXXXX</c>).</summary>
    private static string Escape(string value) => string.Concat(value.Select(character => character < 128
        ? character.ToString()
        : $"\\u{(int)character:X4}"));
}
