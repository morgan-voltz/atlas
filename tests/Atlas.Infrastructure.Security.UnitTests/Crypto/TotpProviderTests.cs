using Atlas.Infrastructure.Security.Crypto;
using FluentAssertions;
using OtpNet;

namespace Atlas.Infrastructure.Security.UnitTests.Crypto;

public sealed class TotpProviderTests
{
    private readonly TotpProvider _provider = new();

    [Fact]
    public void GenerateSecret_returns_a_Base32_encoded_160_bit_secret()
    {
        string secret = _provider.GenerateSecret();

        secret.Should().NotBeNullOrEmpty();
        byte[] decoded = Base32Encoding.ToBytes(secret);
        decoded.Length.Should().Be(20); // 160 bits, conforme RFC 6238
    }

    [Fact]
    public void GenerateSecret_returns_different_values_each_call()
    {
        _provider.GenerateSecret().Should().NotBe(_provider.GenerateSecret());
    }

    [Fact]
    public void BuildProvisioningUri_contains_secret_issuer_algorithm_digits_period()
    {
        string secret = _provider.GenerateSecret();

        string uri = _provider.BuildProvisioningUri(secret, "alice@example.com", "Atlas");

        uri.Should().StartWith("otpauth://totp/");
        uri.Should().Contain($"secret={secret}");
        uri.Should().Contain("issuer=Atlas");
        uri.Should().Contain("algorithm=SHA1");
        uri.Should().Contain("digits=6");
        uri.Should().Contain("period=30");
    }

    [Fact]
    public void TryVerifyCode_accepts_a_code_computed_for_the_current_time_and_returns_its_time_step()
    {
        string secret = _provider.GenerateSecret();
        var totp = new Totp(Base32Encoding.ToBytes(secret));
        DateTime now = DateTime.UtcNow;
        string code = totp.ComputeTotp(now);

        _provider.TryVerifyCode(secret, code, out long timeStep).Should().BeTrue();
        timeStep.Should().Be(TimeStepOf(now));
    }

    [Fact]
    public void TryVerifyCode_returns_the_time_step_of_the_code_when_the_client_clock_is_one_step_ahead()
    {
        // Toléré par la fenêtre (+1 pas) : le pas rendu est celui du code, pas celui de l'horloge du serveur — c'est
        // lui que l'anti-rejeu consomme.
        string secret = _provider.GenerateSecret();
        var totp = new Totp(Base32Encoding.ToBytes(secret));
        DateTime ahead = DateTime.UtcNow.AddSeconds(30);
        string code = totp.ComputeTotp(ahead);

        _provider.TryVerifyCode(secret, code, out long timeStep).Should().BeTrue();
        timeStep.Should().Be(TimeStepOf(ahead));
    }

    [Fact]
    public void TryVerifyCode_rejects_a_random_code()
    {
        string secret = _provider.GenerateSecret();

        _provider.TryVerifyCode(secret, "000000", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TryVerifyCode_rejects_empty_or_whitespace_code(string? code)
    {
        string secret = _provider.GenerateSecret();

        _provider.TryVerifyCode(secret, code!, out _).Should().BeFalse();
    }

    // RFC 6238 §4 : T = ⌊(temps Unix − T0) / X⌋, avec T0 = 0 et X = 30 s.
    private static long TimeStepOf(DateTime utc) => new DateTimeOffset(utc).ToUnixTimeSeconds() / 30;
}
