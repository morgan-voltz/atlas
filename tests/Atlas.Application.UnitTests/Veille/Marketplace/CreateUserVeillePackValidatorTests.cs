using Atlas.Application.Veille.Marketplace.CreateUserVeillePack;
using Atlas.Domain.Veille;
using FluentAssertions;
using FluentValidation.Results;

namespace Atlas.Application.UnitTests.Veille.Marketplace;

/// <summary>
/// Codes de pack utilisateur (F-049) : un code accepté doit rester adressable tel quel dans <c>/veille/packs/{code}/…</c>
/// et appartenir à l'espace de noms <c>u-</c> — les autres codes sont réservés au catalogue système. Le format est
/// vérifié sur le code normalisé (Trim + minuscules), comme le recherchent les handlers.
/// </summary>
public sealed class CreateUserVeillePackValidatorTests
{
    private readonly CreateUserVeillePackValidator _validator = new();

    [Theory]
    [InlineData("u-ma-veille")]
    [InlineData("u-veille-2026")]
    [InlineData("  U-Ma-Veille  ")]
    public void Accepts_well_formed_codes_in_the_user_namespace(string code) =>
        _validator.Validate(Command(code)).IsValid.Should().BeTrue();

    [Theory]
    [InlineData("u-ma veille")]
    [InlineData("u-a/b")]
    [InlineData("u-a?b")]
    [InlineData("u-a#b")]
    [InlineData("u-a%2fb")]
    [InlineData("u-veille-éco")]
    [InlineData("u-")]
    [InlineData("u--double")]
    [InlineData("u-fin-")]
    public void Rejects_malformed_codes(string code)
    {
        ValidationResult result = _validator.Validate(Command(code));

        // Le message ne doit pas laisser croire que les majuscules sont refusées : « U-Ma-Veille » est accepté
        // puis enregistré en minuscules (cf. Accepts_well_formed_codes_in_the_user_namespace).
        CodeError(result).ErrorMessage.Should().Contain("tirets simples")
            .And.Contain("enregistrées en minuscules")
            .And.NotContain("lettres minuscules");
    }

    [Theory]
    [InlineData("cabinet-pi")]
    [InlineData("nouveau-metier")]
    public void Rejects_codes_reserved_to_the_system_catalog(string code)
    {
        ValidationResult result = _validator.Validate(Command(code));

        CodeError(result).ErrorMessage.Should().Contain($"doit commencer par « {VeillePack.UserCodePrefix} »");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Rejects_empty_code(string code) =>
        CodeError(_validator.Validate(Command(code)));

    [Fact]
    public void Rejects_code_longer_than_max_length()
    {
        string code = VeillePack.UserCodePrefix + new string('a', VeillePack.MaxCodeLength);

        CodeError(_validator.Validate(Command(code))).ErrorMessage.Should().Contain($"{VeillePack.MaxCodeLength} caractères");
    }

    private static CreateUserVeillePackCommand Command(string code) =>
        new(Guid.NewGuid(), code, "Ma veille", "desc", [Guid.NewGuid()]);

    /// <summary>Le code invalide produit exactement une erreur (règles en cascade), sur la propriété <c>Code</c>.</summary>
    private static ValidationFailure CodeError(ValidationResult result)
    {
        result.IsValid.Should().BeFalse();
        return result.Errors.Should()
            .ContainSingle(error => error.PropertyName == nameof(CreateUserVeillePackCommand.Code))
            .Subject;
    }
}
