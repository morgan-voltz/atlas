using Atlas.Application.Companies;
using Atlas.Application.Companies.Diffusion;
using Atlas.Application.Companies.SearchCompaniesByName;
using Atlas.Domain.Companies;
using Atlas.Domain.Inpi;
using Atlas.Domain.Security;
using Atlas.Domain.Users;
using Atlas.Shared.Result;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Atlas.Application.UnitTests.Companies.Diffusion;
using static Atlas.Application.UnitTests.Companies.Diffusion.DiffusionTestKit;

namespace Atlas.Application.UnitTests.Companies;

public class SearchCompaniesByNameHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 27, 12, 0, 0, TimeSpan.Zero);

    private readonly IInpiCredentialsRepository _credentials = Substitute.For<IInpiCredentialsRepository>();
    private readonly ICryptoService _crypto = Substitute.For<ICryptoService>();
    private readonly ICompanyDataProvider _provider = Substitute.For<ICompanyDataProvider>();

    public SearchCompaniesByNameHandlerTests()
    {
        _crypto.Decrypt(Arg.Any<string>()).Returns("decrypted");
    }

    [Fact]
    public async Task Handle_returns_mapped_paged_results()
    {
        GiveConnectedAccount();
        StubPage(
            new CompanySummary(Siren.Create("552032534").Value!, "RENAULT", "Boulogne-Billancourt", new Naf("2910Z", null), StatutDiffusion.Diffusible, TypePersonne.Morale),
            new CompanySummary(Siren.Create("954506077").Value!, "RENAULT TRUCKS", "Saint-Priest", null, StatutDiffusion.Diffusible, TypePersonne.Morale));

        Result<PagedResult<CompanySummaryDto>> result = await CreateHandler()
            .Handle(new SearchCompaniesByNameQuery(Guid.NewGuid(), "renault"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Items.Should().HaveCount(2);
        result.Value!.Items[0].Siren.Should().Be("552032534");
        result.Value!.Items[0].NafCode.Should().Be("2910Z");
        result.Value!.Items[0].StatutDiffusion.Should().Be("Diffusible");
        result.Value!.TotalCount.Should().Be(2);
    }

    [Theory]
    [InlineData(StatutDiffusion.Partielle, TypePersonne.Physique)]
    [InlineData(StatutDiffusion.Inconnu, TypePersonne.Physique)]
    [InlineData(StatutDiffusion.Partielle, TypePersonne.Inconnu)]
    [InlineData(StatutDiffusion.Inconnu, TypePersonne.Inconnu)]
    public async Task A_restricted_natural_person_is_never_listed(StatutDiffusion statut, TypePersonne type)
    {
        // Même masqué, un résultat confirmerait le lien nom ↔ SIREN que l'opposition interdit.
        GiveConnectedAccount();
        StubPage(
            Summary(DiffusibleSiren, StatutDiffusion.Diffusible, TypePersonne.Morale, "ZZDIFFUSIBLE"),
            Summary(EiSiren, statut, type));

        Result<PagedResult<CompanySummaryDto>> result = await CreateHandler()
            .Handle(new SearchCompaniesByNameQuery(Guid.NewGuid(), "zz"), CancellationToken.None);

        result.Value!.Items.Select(item => item.Siren).Should().Equal(DiffusibleSiren.Value);
        result.Value!.TotalCount.Should().Be(1);
        result.Value!.Items.Should().NotContain(item => item.Denomination == Sentinel);
    }

    [Fact]
    public async Task A_restricted_legal_person_is_listed_with_its_status_in_minimal_mode_and_excluded_in_strict_mode()
    {
        GiveConnectedAccount();
        StubPage(Summary(PmSiren, StatutDiffusion.Partielle, TypePersonne.Morale, "ZZSOCIETE"));

        Result<PagedResult<CompanySummaryDto>> minimal = await CreateHandler(DiffusionMode.Minimale)
            .Handle(new SearchCompaniesByNameQuery(Guid.NewGuid(), "zz"), CancellationToken.None);
        Result<PagedResult<CompanySummaryDto>> strict = await CreateHandler(DiffusionMode.Stricte)
            .Handle(new SearchCompaniesByNameQuery(Guid.NewGuid(), "zz"), CancellationToken.None);

        minimal.Value!.Items.Should().ContainSingle()
            .Which.Should().Be(new CompanySummaryDto(PmSiren.Value, "ZZSOCIETE", "Lyon", "4322A", "Partielle"));
        strict.Value!.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task A_page_entirely_filtered_is_an_empty_page_not_an_error()
    {
        GiveConnectedAccount();
        StubPage(Summary(EiSiren, StatutDiffusion.Partielle, TypePersonne.Physique));

        Result<PagedResult<CompanySummaryDto>> result = await CreateHandler()
            .Handle(new SearchCompaniesByNameQuery(Guid.NewGuid(), "zzsentinelle"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Items.Should().BeEmpty();
        result.Value!.TotalCount.Should().Be(0);
    }

    [Fact]
    public async Task Exclusions_are_logged_as_counts_without_the_term_or_any_name()
    {
        GiveConnectedAccount();
        StubPage(
            Summary(EiSiren, StatutDiffusion.Partielle, TypePersonne.Physique),
            Summary(Siren.Create("000000042").Value, StatutDiffusion.Inconnu, TypePersonne.Physique));
        var logger = new RecordingLogger<DiffusableCompanyReader>();
        var handler = new SearchCompaniesByNameHandler(
            _credentials,
            _crypto,
            new DiffusableCompanyReader(_provider, Policy(), new RestrictedSirenObservations(), logger),
            Substitute.For<MediatR.IPublisher>());

        await handler.Handle(new SearchCompaniesByNameQuery(Guid.NewGuid(), "dupont jean"), CancellationToken.None);

        logger.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning);
        logger.Mentions("dupont").Should().BeFalse();
        logger.Mentions(Sentinel).Should().BeFalse();
    }

    [Fact]
    public async Task Handle_without_connected_inpi_account_fails()
    {
        _credentials.GetByUserIdAsync(Arg.Any<UserId>(), Arg.Any<CancellationToken>()).Returns((InpiCredentials?)null);

        Result<PagedResult<CompanySummaryDto>> result = await CreateHandler()
            .Handle(new SearchCompaniesByNameQuery(Guid.NewGuid(), "renault"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.not_connected");
    }

    [Fact]
    public async Task Handle_propagates_provider_unavailable()
    {
        GiveConnectedAccount();
        _provider.SearchByNameAsync(Arg.Any<CompanySearchQuery>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<PagedResult<CompanySummary>>.Fail(InpiErrors.Unavailable));

        Result<PagedResult<CompanySummaryDto>> result = await CreateHandler()
            .Handle(new SearchCompaniesByNameQuery(Guid.NewGuid(), "renault"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.unavailable");
    }

    private SearchCompaniesByNameHandler CreateHandler(DiffusionMode mode = DiffusionMode.Minimale) =>
        new(_credentials, _crypto, Reader(_provider, mode), Substitute.For<MediatR.IPublisher>());

    private void StubPage(params CompanySummary[] items) =>
        _provider.SearchByNameAsync(Arg.Any<CompanySearchQuery>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<PagedResult<CompanySummary>>.Ok(
                new PagedResult<CompanySummary>(items, Page: 1, PageSize: 20, TotalCount: items.Length)));

    private void GiveConnectedAccount() =>
        _credentials.GetByUserIdAsync(Arg.Any<UserId>(), Arg.Any<CancellationToken>())
            .Returns(InpiCredentials.Create(new UserId(Guid.NewGuid()), "enc-u", "enc-p", Now));
}
