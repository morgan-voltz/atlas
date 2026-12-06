using Atlas.Application.Companies.Diffusion;
using Atlas.Domain.Companies;
using Atlas.Shared.Result;
using FluentAssertions;

namespace Atlas.Application.UnitTests.Companies.Diffusion;

/// <summary>
/// Configuration fail-safe (doc 04 §12.5) : section absente = mode minimal ; toute valeur que le binder .NET aurait
/// acceptée en silence (« 2 », « -1 », « Minimale,Stricte ») est refusée.
/// </summary>
public sealed class DiffusionSettingsTests
{
    [Theory]
    [InlineData(null, DiffusionMode.Minimale)]
    [InlineData("Minimale", DiffusionMode.Minimale)]
    [InlineData("minimale", DiffusionMode.Minimale)]
    [InlineData(" Stricte ", DiffusionMode.Stricte)]
    [InlineData("STRICTE", DiffusionMode.Stricte)]
    public void Valid_modes_are_accepted(string? raw, DiffusionMode expected)
    {
        Result<DiffusionSettings> settings = DiffusionSettings.Create(raw, []);

        settings.IsSuccess.Should().BeTrue();
        settings.Value!.Mode.Should().Be(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("Strcte")]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("7")]
    [InlineData("-1")]
    [InlineData("Minimale,Stricte")]
    [InlineData("Stricte, Minimale")]
    public void Any_other_mode_is_refused(string raw)
    {
        Result<DiffusionSettings> settings = DiffusionSettings.Create(raw, []);

        settings.IsFailure.Should().BeTrue();
        settings.Error!.Code.Should().Be("configuration.diffusion_invalide");
    }

    [Fact]
    public void The_local_opposition_list_accepts_arrays_and_separated_values()
    {
        Result<DiffusionSettings> settings =
            DiffusionSettings.Create("Minimale", ["000000018", "000000026, 552032534", null, " "]);

        settings.IsSuccess.Should().BeTrue();
        settings.Value!.SirensRestreints.Select(siren => siren.Value)
            .Should().BeEquivalentTo("000000018", "000000026", "552032534");
    }

    [Fact]
    public void An_invalid_siren_in_the_local_opposition_list_is_refused_without_echoing_it()
    {
        Result<DiffusionSettings> settings = DiffusionSettings.Create("Minimale", ["000000018", "123456789"]);

        settings.IsFailure.Should().BeTrue();
        settings.Error!.Message.Should().NotContain("123456789");
    }

    [Fact]
    public void The_default_is_the_minimal_mode_without_local_opposition()
    {
        DiffusionSettings.Default.Mode.Should().Be(DiffusionMode.Minimale);
        DiffusionSettings.Default.SirensRestreints.Should().BeEmpty();
        DiffusionSettings.Default.SirensRestreints.Should().NotContain(Siren.Create("000000018").Value);
    }
}
