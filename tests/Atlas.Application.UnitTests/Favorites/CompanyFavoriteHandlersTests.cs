using Atlas.Application.Companies.Diffusion;
using Atlas.Application.Favorites;
using Atlas.Application.Favorites.AddCompanyFavorite;
using Atlas.Application.UnitTests.Common;
using Atlas.Application.Favorites.GetMyCompanyFavorites;
using Atlas.Application.Favorites.RemoveCompanyFavorite;
using Atlas.Domain.Common;
using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Inpi;
using Atlas.Domain.Security;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using Atlas.Shared.Result;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static Atlas.Application.UnitTests.Companies.Diffusion.DiffusionTestKit;

namespace Atlas.Application.UnitTests.Favorites;

public class CompanyFavoriteHandlersTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 28, 10, 0, 0, TimeSpan.Zero);

    // SIREN valide (passe le Luhn) : Carrefour.
    private const string ValidSiren = "652014051";

    private readonly ICompanyFavoriteRepository _favorites = Substitute.For<ICompanyFavoriteRepository>();
    private readonly ICompanyFavoriteSnapshotRepository _snapshots = Substitute.For<ICompanyFavoriteSnapshotRepository>();
    private readonly IFavoriteEventRepository _events = Substitute.For<IFavoriteEventRepository>();
    private readonly IFeedItemFavoriteMatchRepository _mentions = Substitute.For<IFeedItemFavoriteMatchRepository>();
    private readonly IInpiCredentialsRepository _inpiCredentials = Substitute.For<IInpiCredentialsRepository>();
    private readonly ICryptoService _crypto = Substitute.For<ICryptoService>();
    private readonly ICompanyDataProvider _provider = ProviderWithDiffusibleSheets();
    private readonly IDateTimeProvider _clock = Substitute.For<IDateTimeProvider>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();

    public CompanyFavoriteHandlersTests()
    {
        _clock.UtcNow.Returns(Now);
        _crypto.Decrypt(Arg.Any<string>()).Returns("decrypted");
        _inpiCredentials.GetByUserIdAsync(Arg.Any<UserId>(), Arg.Any<CancellationToken>())
            .Returns(InpiCredentials.Create(UserId.New(), "enc-u", "enc-p", Now));
    }

    private AddCompanyFavoriteHandler AddHandler(DiffusionMode mode = DiffusionMode.Minimale) =>
        new(_favorites, _inpiCredentials, _crypto, Reader(_provider, mode), _clock, _unitOfWork,
            NullLogger<AddCompanyFavoriteHandler>.Instance);

    private RemoveCompanyFavoriteHandler RemoveHandler() => new(_favorites, _snapshots, _events, _mentions, _unitOfWork);

    // ── Add ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Add_returns_invalid_siren_when_format_is_wrong()
    {
        Result result = await AddHandler().Handle(
            new AddCompanyFavoriteCommand(Guid.NewGuid(), "ABC"),
            CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("favorites.invalid_siren");
        await _favorites.DidNotReceive().AddAsync(Arg.Any<CompanyFavorite>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Add_returns_already_favorite_when_existing_without_calling_the_inpi()
    {
        Guid userId = Guid.NewGuid();
        Siren siren = Siren.Create(ValidSiren).Value;
        _favorites.GetByUserAndSirenAsync(new UserId(userId), siren, Arg.Any<CancellationToken>())
            .Returns(CompanyFavorite.Mark(new UserId(userId), siren, "Carrefour", Now));

        Result result = await AddHandler().Handle(
            new AddCompanyFavoriteCommand(userId, ValidSiren),
            CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("favorites.company_already_favorite");
        await _favorites.DidNotReceive().AddAsync(Arg.Any<CompanyFavorite>(), Arg.Any<CancellationToken>());
        await _provider.DidNotReceive().GetBySirenAsync(
            Arg.Any<Siren>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Add_keeps_the_name_read_from_the_registry_for_a_diffusible_company()
    {
        Guid userId = Guid.NewGuid();
        StubSheet(_provider, Diffusible(Siren.Create(ValidSiren).Value, "CARREFOUR"));

        Result result = await AddHandler().Handle(
            new AddCompanyFavoriteCommand(userId, ValidSiren),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _favorites.Received(1).AddAsync(
            Arg.Is<CompanyFavorite>(f =>
                f.UserId == new UserId(userId)
                && f.Siren.Value == ValidSiren
                && f.NameSnapshot == "CARREFOUR"
                && f.AddedAt == Now),
            Arg.Any<CancellationToken>());
        await _unitOfWork.ShouldHaveSavedOnceExpectingAsync(UniqueConstraint.CompanyFavoriteUserSiren);
    }

    [Fact]
    public async Task Add_returns_already_favorite_when_a_concurrent_addition_wins_the_race()
    {
        // Double clic : les deux ajouts passent le contrôle, l'index unique refuse le second (docs/17 §16).
        _unitOfWork.LosesNextInsertRaceOn(UniqueConstraint.CompanyFavoriteUserSiren);
        var handler = new AddCompanyFavoriteHandler(_favorites, _clock, _unitOfWork);

        Result result = await handler.Handle(
            new AddCompanyFavoriteCommand(Guid.NewGuid(), ValidSiren, "Carrefour SA"),
            CancellationToken.None);

        result.Error!.Code.Should().Be("favorites.company_already_favorite");
    }

    [Theory]
    [InlineData(DiffusionMode.Minimale, TypePersonne.Physique)]
    [InlineData(DiffusionMode.Minimale, TypePersonne.Morale)]
    [InlineData(DiffusionMode.Stricte, TypePersonne.Morale)]
    public async Task Add_keeps_no_name_for_a_restricted_company(DiffusionMode mode, TypePersonne type)
    {
        // Données conservées indépendantes du mode : même une personne morale restreinte (dénomination visible sur la
        // fiche en mode minimal) n'a pas de nom conservé.
        StubSheet(_provider, Company(EiSiren, StatutDiffusion.Partielle, type));

        Result result = await AddHandler(mode).Handle(
            new AddCompanyFavoriteCommand(Guid.NewGuid(), EiSiren.Value),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _favorites.Received(1).AddAsync(
            Arg.Is<CompanyFavorite>(f => f.NameSnapshot == null), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Add_succeeds_without_a_name_when_the_inpi_account_is_not_connected()
    {
        _inpiCredentials.GetByUserIdAsync(Arg.Any<UserId>(), Arg.Any<CancellationToken>()).Returns((InpiCredentials?)null);

        Result result = await AddHandler().Handle(
            new AddCompanyFavoriteCommand(Guid.NewGuid(), ValidSiren),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _favorites.Received(1).AddAsync(
            Arg.Is<CompanyFavorite>(f => f.NameSnapshot == null), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Add_succeeds_without_a_name_when_the_sheet_cannot_be_read()
    {
        _provider.GetBySirenAsync(Arg.Any<Siren>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<UniteLegale>.Fail(InpiErrors.Unavailable));

        Result result = await AddHandler().Handle(
            new AddCompanyFavoriteCommand(Guid.NewGuid(), ValidSiren),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _favorites.Received(1).AddAsync(
            Arg.Is<CompanyFavorite>(f => f.NameSnapshot == null), Arg.Any<CancellationToken>());
    }

    // ── Remove ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Remove_returns_not_favorite_when_missing()
    {
        Result result = await RemoveHandler().Handle(
            new RemoveCompanyFavoriteCommand(Guid.NewGuid(), ValidSiren),
            CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("favorites.company_not_favorite");
        await _events.DidNotReceive().RemoveForUserAndSirenAsync(
            Arg.Any<UserId>(), Arg.Any<Siren>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Remove_deletes_the_favorite_and_its_derived_data()
    {
        Guid userId = Guid.NewGuid();
        Siren siren = Siren.Create(ValidSiren).Value;
        CompanyFavorite existing = CompanyFavorite.Mark(new UserId(userId), siren, null, Now);
        _favorites.GetByUserAndSirenAsync(new UserId(userId), siren, Arg.Any<CancellationToken>())
            .Returns(existing);
        CompanyFavoriteSnapshot snapshot = CompanyFavoriteSnapshot.Capture(
            new UserId(userId), siren, CompanyFavoriteSnapshotValues.WithIdentityWithheld("5710", "4711D"), Now);
        _snapshots.GetCurrentAsync(new UserId(userId), siren, Arg.Any<CancellationToken>()).Returns(snapshot);

        Result result = await RemoveHandler().Handle(
            new RemoveCompanyFavoriteCommand(userId, ValidSiren),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _favorites.Received(1).RemoveAsync(existing, Arg.Any<CancellationToken>());
        await _snapshots.Received(1).RemoveAsync(snapshot, Arg.Any<CancellationToken>());
        await _events.Received(1).RemoveForUserAndSirenAsync(new UserId(userId), siren, Arg.Any<CancellationToken>());
        await _mentions.Received(1).RemoveForUserAndSirenAsync(new UserId(userId), siren, Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    // ── Get ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Get_returns_favorites_ordered_by_AddedAt_desc()
    {
        Guid userId = Guid.NewGuid();
        Siren siren1 = Siren.Create(ValidSiren).Value;
        Siren siren2 = Siren.Create("652014051").Value;

        _favorites.GetByUserAsync(new UserId(userId), Arg.Any<CancellationToken>())
            .Returns(new List<CompanyFavorite>
            {
                CompanyFavorite.Mark(new UserId(userId), siren1, "Plus ancien", Now.AddDays(-2)),
                CompanyFavorite.Mark(new UserId(userId), siren2, "Plus récent", Now),
            });

        var handler = new GetMyCompanyFavoritesHandler(_favorites, Policy());

        Result<IReadOnlyList<CompanyFavoriteDto>> result =
            await handler.Handle(new GetMyCompanyFavoritesQuery(userId), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Should().HaveCount(2);
        result.Value![0].Name.Should().Be("Plus récent");
        result.Value![1].Name.Should().Be("Plus ancien");
    }
}
