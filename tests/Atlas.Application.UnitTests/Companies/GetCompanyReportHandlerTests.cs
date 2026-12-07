using Atlas.Application.Companies.Diffusion;
using Atlas.Application.Companies.GetCompanyReport;
using Atlas.Application.Search;
using Atlas.Domain.Companies;
using Atlas.Domain.Companies.Attachments;
using Atlas.Domain.Inpi;
using Atlas.Domain.Security;
using Atlas.Domain.Users;
using Atlas.Shared.Result;
using FluentAssertions;
using MediatR;
using NSubstitute;
using static Atlas.Application.UnitTests.Companies.Diffusion.DiffusionTestKit;

namespace Atlas.Application.UnitTests.Companies;

/// <summary>Rapport PDF (F-022) soumis à la politique de diffusion (doc 04 §12.5).</summary>
public class GetCompanyReportHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private readonly IInpiCredentialsRepository _credentials = Substitute.For<IInpiCredentialsRepository>();
    private readonly ICryptoService _crypto = Substitute.For<ICryptoService>();
    private readonly ICompanyDataProvider _provider = ProviderWithDiffusibleSheets();
    private readonly IPublisher _publisher = Substitute.For<IPublisher>();

    public GetCompanyReportHandlerTests()
    {
        _crypto.Decrypt(Arg.Any<string>()).Returns("decrypted");
        _credentials.GetByUserIdAsync(Arg.Any<UserId>(), Arg.Any<CancellationToken>())
            .Returns(InpiCredentials.Create(UserId.New(), "enc-u", "enc-p", Now));
        _provider.GetAttachmentsAsync(Arg.Any<Siren>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<CompanyAttachment>>.Ok(
            [
                new CompanyAttachment("acte-1", AttachmentType.Acte, $"{Sentinel}_statuts.pdf", new DateOnly(2024, 1, 2), null, false),
            ]));
    }

    [Fact]
    public async Task A_restricted_company_report_is_refused_in_strict_mode()
    {
        StubSheet(_provider, Company(EiSiren, StatutDiffusion.Partielle, TypePersonne.Physique));

        Result<CompanyReportDto> result = await Handler(DiffusionMode.Stricte)
            .Handle(new GetCompanyReportQuery(Guid.NewGuid(), EiSiren.Value), CancellationToken.None);

        result.Error!.Code.Should().Be("companies.diffusion_restreinte");
        await _provider.DidNotReceive().GetAttachmentsAsync(
            Arg.Any<Siren>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>());
        await _publisher.DidNotReceive().Publish(Arg.Any<SearchPerformedNotification>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_restricted_company_report_is_masked_with_neutral_labels_in_minimal_mode()
    {
        StubSheet(_provider, Company(EiSiren, StatutDiffusion.Partielle, TypePersonne.Physique));

        Result<CompanyReportDto> result = await Handler(DiffusionMode.Minimale)
            .Handle(new GetCompanyReportQuery(Guid.NewGuid(), EiSiren.Value), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Company.Denomination.Should().BeNull();
        result.Value!.Company.Diffusion.Niveau.Should().Be("IdentiteMasquee");
        result.Value!.Attachments.Should().ContainSingle().Which.Name.Should().Be("Acte");
        System.Text.Json.JsonSerializer.Serialize(result.Value).Should().NotContainAny(Sentinel, "ZZRUE", SentinelDirigeant);
        await _publisher.Received(1).Publish(Arg.Any<SearchPerformedNotification>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failing_attachment_list_gives_an_empty_list()
    {
        _provider.GetAttachmentsAsync(Arg.Any<Siren>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<CompanyAttachment>>.Fail(InpiErrors.Unavailable));

        Result<CompanyReportDto> result = await Handler(DiffusionMode.Minimale)
            .Handle(new GetCompanyReportQuery(Guid.NewGuid(), DiffusibleSiren.Value), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Company.Denomination.Should().Be("RENAULT");
        result.Value!.Attachments.Should().BeEmpty();
    }

    private GetCompanyReportHandler Handler(DiffusionMode mode) =>
        new(_credentials, _crypto, Reader(_provider, mode), _publisher);
}
