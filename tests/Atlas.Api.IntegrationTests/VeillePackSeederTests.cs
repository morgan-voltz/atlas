using System.Collections.Concurrent;
using Atlas.Api.Veille;
using Atlas.Domain.Common;
using Atlas.Domain.Users;
using Atlas.Domain.Veille;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Amorçage du catalogue de packs système (F-042) face au squat de code (F-049) : le seeder ne doit jamais modifier un
/// pack non système. Tests unitaires (dépendances substituées, sans base ni Docker), placés ici parce que le seeder et
/// le catalogue sont internes à <c>Atlas.Api</c>.
/// </summary>
public sealed class VeillePackSeederTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private readonly IVeillePackRepository _packs = Substitute.For<IVeillePackRepository>();
    private readonly IFeedSourceRepository _sources = Substitute.For<IFeedSourceRepository>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly IDateTimeProvider _clock = Substitute.For<IDateTimeProvider>();

    public VeillePackSeederTests()
    {
        _clock.UtcNow.Returns(Now);

        // Toutes les sources du catalogue sont résolues, comme après FeedSourceSeeder.
        _sources.GetByUrlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => FeedSource.Create(
                "Source", call.Arg<string>(), FeedSourceType.Rss, TimeSpan.FromMinutes(30), Now).Value);
    }

    [Fact]
    public void Catalog_codes_are_unique_well_formed_system_codes()
    {
        IReadOnlyList<string> codes = VeilleCatalog.Packs.Select(pack => pack.Code).ToList();

        codes.Should().OnlyHaveUniqueItems();
        codes.Should().OnlyContain(code => VeillePack.IsWellFormedCode(code) && !VeillePack.IsUserNamespaceCode(code));
        VeilleCatalog.Packs.Should().OnlyContain(
            pack => VeillePack.Create(pack.Code, pack.Name, pack.Description, Now).IsSuccess);
    }

    [Fact]
    public async Task Creates_every_catalog_pack_as_a_system_pack_when_absent()
    {
        IReadOnlyList<string> errors = await SeedAsync(VeilleCatalog.Packs);

        await _packs.Received(VeilleCatalog.Packs.Count).AddAsync(
            Arg.Is<VeillePack>(pack => pack.IsSystemPack), Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        errors.Should().BeEmpty();
    }

    [Fact]
    public async Task Never_touches_a_user_pack_holding_a_catalog_code_logs_an_error_and_continues()
    {
        // Un pack utilisateur hérité porte le code d'un pack du catalogue, qui passe en version 2 : sans garde, le
        // seeder montait la version du pack de l'utilisateur et remplaçait ses sources par celles du catalogue.
        VeilleCatalog.CatalogPack squatted = new(
            "veille-juridique", "Veille juridique", "Pack système", 2, [VeilleCatalog.Legifrance]);
        VeilleCatalog.CatalogPack other = new(
            "veille-sociale", "Veille sociale", "Pack système", 1, [VeilleCatalog.ServicePublicPro]);
        VeillePack userPack = LegacyUserPack(squatted.Code);
        FeedSourceId ownSource = FeedSourceId.New();
        userPack.SetSources([ownSource]);
        _packs.GetByCodeAsync(squatted.Code, Arg.Any<CancellationToken>()).Returns(userPack);

        IReadOnlyList<string> errors = await SeedAsync([squatted, other]);

        userPack.Version.Should().Be(1);
        userPack.SourceIds.Should().Equal(ownSource);
        userPack.IsSystemPack.Should().BeFalse();
        _packs.DidNotReceive().Update(Arg.Any<VeillePack>());
        await _packs.DidNotReceive().AddAsync(
            Arg.Is<VeillePack>(pack => pack.Code == squatted.Code), Arg.Any<CancellationToken>());

        // … et le seeder poursuit avec les packs suivants.
        await _packs.Received(1).AddAsync(
            Arg.Is<VeillePack>(pack => pack.Code == other.Code && pack.IsSystemPack), Arg.Any<CancellationToken>());

        errors.Should().ContainSingle()
            .Which.Should().Contain(squatted.Code).And.Contain(userPack.Id.Value.ToString());
    }

    [Fact]
    public async Task Upgrades_an_existing_system_pack_when_the_catalog_version_is_higher()
    {
        VeilleCatalog.CatalogPack upgraded = new(
            "veille-juridique", "Veille juridique", "Pack système", 2, [VeilleCatalog.Legifrance, VeilleCatalog.Cnil]);
        VeillePack systemPack = VeillePack.Create(upgraded.Code, upgraded.Name, upgraded.Description, Now).Value!;
        systemPack.SetSources([FeedSourceId.New()]);
        _packs.GetByCodeAsync(upgraded.Code, Arg.Any<CancellationToken>()).Returns(systemPack);

        IReadOnlyList<string> errors = await SeedAsync([upgraded]);

        systemPack.Version.Should().Be(2);
        systemPack.SourceIds.Should().HaveCount(2);
        _packs.Received(1).Update(systemPack);
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        errors.Should().BeEmpty();
    }

    [Fact]
    public async Task Logs_an_error_and_skips_a_catalog_pack_whose_code_is_invalid_for_a_system_pack()
    {
        VeilleCatalog.CatalogPack invalid = new(
            "u-pack-systeme", "Pack mal nommé", "Préfixe réservé aux packs utilisateurs", 1, [VeilleCatalog.Cnil]);

        IReadOnlyList<string> errors = await SeedAsync([invalid]);

        await _packs.DidNotReceive().AddAsync(Arg.Any<VeillePack>(), Arg.Any<CancellationToken>());
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
        errors.Should().ContainSingle().Which.Should().Contain(invalid.Code);
    }

    /// <summary>Exécute le seeder sur <paramref name="catalog"/> et renvoie les messages journalisés en erreur.</summary>
    private async Task<IReadOnlyList<string>> SeedAsync(IReadOnlyList<VeilleCatalog.CatalogPack> catalog)
    {
        using var logs = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddSingleton(_packs);
        services.AddSingleton(_sources);
        services.AddSingleton(_unitOfWork);
        services.AddSingleton(_clock);
        services.AddLogging(logging => logging.AddProvider(logs));

        await using (ServiceProvider provider = services.BuildServiceProvider())
        {
            await VeillePackSeeder.SeedAsync(provider, catalog);
        }

        return logs.Errors;
    }

    /// <summary>
    /// Pack utilisateur créé avant l'espace de noms <c>u-</c> : le domaine refuse désormais un tel code pour un pack
    /// utilisateur, on le force donc comme le fait la réhydratation EF Core d'une ligne existante.
    /// </summary>
    private static VeillePack LegacyUserPack(string code)
    {
        VeillePack pack = VeillePack.CreateUserPack(UserId.New(), "u-provisoire", "Pack d'un utilisateur", "desc", Now).Value!;
        typeof(VeillePack).GetProperty(nameof(VeillePack.Code))!.SetValue(pack, code);
        return pack;
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

        public IReadOnlyList<string> Errors =>
            _entries.Where(entry => entry.Level >= LogLevel.Error).Select(entry => entry.Message).ToList();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(_entries);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(ConcurrentQueue<(LogLevel Level, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }
}
