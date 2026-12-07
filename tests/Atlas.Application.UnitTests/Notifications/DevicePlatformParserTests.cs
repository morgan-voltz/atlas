using Atlas.Application.Notifications.RegisterDevice;
using Atlas.Domain.Notifications;
using FluentAssertions;

namespace Atlas.Application.UnitTests.Notifications;

/// <summary>
/// Plateforme d'un appareil (F-020, <c>docs/17</c> §14, P7) : le nom d'une valeur de <see cref="DevicePlatform"/>, rien
/// d'autre — contrat documenté de <c>POST /devices</c> (<c>docs/11</c>).
/// </summary>
public sealed class DevicePlatformParserTests
{
    [Theory]
    [InlineData("FcmAndroid", DevicePlatform.FcmAndroid)]
    [InlineData("apnsios", DevicePlatform.ApnsIos)]
    [InlineData("WINDOWSWNS", DevicePlatform.WindowsWns)]
    [InlineData(" MacOsApns ", DevicePlatform.MacOsApns)]
    public void A_platform_name_is_read_whatever_its_case(string value, DevicePlatform expected)
    {
        DevicePlatformParser.TryParse(value, out DevicePlatform platform).Should().BeTrue();
        platform.Should().Be(expected);
    }

    [Theory]
    [InlineData("42")] // valeur numérique non définie
    [InlineData("3")] // valeur numérique définie : Enum.TryParse la lisait WindowsWns
    [InlineData("+3")]
    [InlineData("FcmAndroid, ApnsIos")] // Enum.TryParse combinait 1 | 2 = WindowsWns
    [InlineData("FcmAndroid,ApnsIos")]
    [InlineData("BlackBerry")]
    [InlineData("Fcm Android")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    public void Anything_but_a_platform_name_is_refused(string? value)
    {
        DevicePlatformParser.TryParse(value, out _).Should().BeFalse();
    }
}
