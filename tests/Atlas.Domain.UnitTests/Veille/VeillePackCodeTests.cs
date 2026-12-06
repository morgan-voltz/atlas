using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using FluentAssertions;

namespace Atlas.Domain.UnitTests.Veille;

/// <summary>
/// Codes de pack : format sûr (adressable tel quel dans <c>/veille/packs/{code}/…</c>) et espaces de noms disjoints
/// entre packs système (catalogue F-042) et packs utilisateurs (F-049, préfixe <c>u-</c>) — un utilisateur ne peut
/// pas prendre le code d'un pack du catalogue, actuel ou futur.
/// </summary>
public sealed class VeillePackCodeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly UserId Author = UserId.New();

    [Theory]
    [InlineData("cabinet-pi")]
    [InlineData("u-veille-brevets")]
    [InlineData("pack2026")]
    [InlineData("a")]
    public void Well_formed_codes_are_accepted(string code) =>
        VeillePack.IsWellFormedCode(code).Should().BeTrue();

    [Theory]
    [InlineData("")]
    [InlineData("ma veille")]
    [InlineData("a/b")]
    [InlineData("a?b")]
    [InlineData("a#b")]
    [InlineData("a%2fb")]
    [InlineData("a.b")]
    [InlineData("a_b")]
    [InlineData("veille-éco")]
    [InlineData("Cabinet-PI")]
    [InlineData("-debut")]
    [InlineData("fin-")]
    [InlineData("double--tiret")]
    public void Malformed_codes_are_rejected(string code) =>
        VeillePack.IsWellFormedCode(code).Should().BeFalse();

    [Fact]
    public void Code_longer_than_max_length_is_rejected()
    {
        VeillePack.IsWellFormedCode(new string('a', VeillePack.MaxCodeLength)).Should().BeTrue();
        VeillePack.IsWellFormedCode(new string('a', VeillePack.MaxCodeLength + 1)).Should().BeFalse();
    }

    [Fact]
    public void NormalizeCode_trims_and_lowercases_like_the_handlers()
    {
        VeillePack.NormalizeCode("  U-Ma-Veille ").Should().Be("u-ma-veille");
        VeillePack.NormalizeCode(null).Should().BeEmpty();
    }

    [Theory]
    [InlineData("u-ma veille")]
    [InlineData("u-a/b")]
    [InlineData("u-")]
    [InlineData("u--x")]
    public void CreateUserPack_rejects_malformed_codes(string code)
    {
        Result<VeillePack> result = VeillePack.CreateUserPack(Author, code, "Nom", "desc", Now);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("veille.invalid_veille_pack");
    }

    [Theory]
    [InlineData("cabinet-pi")]
    [InlineData("nouveau-metier")]
    [InlineData("user-ma-veille")]
    public void CreateUserPack_rejects_codes_outside_the_user_namespace(string code)
    {
        // « cabinet-pi » : code d'un pack du catalogue actuel ; « nouveau-metier » : code qu'un futur pack du catalogue
        // pourrait prendre. Les deux sont hors de l'espace « u- », donc jamais attribuables à un pack utilisateur.
        Result<VeillePack> result = VeillePack.CreateUserPack(Author, code, "Nom", "desc", Now);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("veille.invalid_veille_pack");
        result.Error.Message.Should().Contain(VeillePack.UserCodePrefix);
    }

    [Fact]
    public void CreateUserPack_normalizes_then_accepts_a_code_in_the_user_namespace()
    {
        VeillePack pack = VeillePack.CreateUserPack(Author, "  U-Ma-Veille ", "Ma veille", "desc", Now).Value!;

        pack.Code.Should().Be("u-ma-veille");
        VeillePack.IsUserNamespaceCode(pack.Code).Should().BeTrue();
    }

    [Theory]
    [InlineData("u-pack-systeme")]
    [InlineData("ma veille")]
    [InlineData("a/b")]
    public void System_pack_rejects_malformed_codes_and_the_user_namespace(string code)
    {
        Result<VeillePack> result = VeillePack.Create(code, "Pack", "desc", Now);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("veille.invalid_veille_pack");
    }
}
