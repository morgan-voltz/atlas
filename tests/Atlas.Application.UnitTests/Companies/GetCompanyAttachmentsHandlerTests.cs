using Atlas.Application.Companies.Diffusion;
using Atlas.Application.Companies.GetCompanyAttachments;
using Atlas.Domain.Companies;
using Atlas.Domain.Companies.Attachments;
using Atlas.Domain.Inpi;
using Atlas.Domain.Security;
using Atlas.Domain.Users;
using Atlas.Shared.Result;
using FluentAssertions;
using NSubstitute;
using static Atlas.Application.UnitTests.Companies.Diffusion.DiffusionTestKit;

namespace Atlas.Application.UnitTests.Companies;

public class GetCompanyAttachmentsHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 29, 12, 0, 0, TimeSpan.Zero);

    private readonly IInpiCredentialsRepository _inpiCredentials = Substitute.For<IInpiCredentialsRepository>();
    private readonly ICryptoService _crypto = Substitute.For<ICryptoService>();
    private readonly ICompanyDataProvider _companyProvider = ProviderWithDiffusibleSheets();

    public GetCompanyAttachmentsHandlerTests()
    {
        _crypto.Decrypt(Arg.Any<string>()).Returns(ci => ci.ArgAt<string>(0) + "-dec");
    }

    private GetCompanyAttachmentsHandler CreateHandler(DiffusionMode mode = DiffusionMode.Minimale) =>
        new(_inpiCredentials, _crypto, Reader(_companyProvider, mode));

    [Fact]
    public async Task Handle_returns_invalid_siren_when_format_wrong()
    {
        Result<IReadOnlyList<CompanyAttachmentDto>> result = await CreateHandler()
            .Handle(new GetCompanyAttachmentsQuery(Guid.NewGuid(), "ABC"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("companies.invalid_siren");
    }

    [Fact]
    public async Task Handle_returns_not_connected_when_no_inpi_credentials()
    {
        _inpiCredentials.GetByUserIdAsync(Arg.Any<UserId>(), Arg.Any<CancellationToken>())
            .Returns((InpiCredentials?)null);

        Result<IReadOnlyList<CompanyAttachmentDto>> result = await CreateHandler()
            .Handle(new GetCompanyAttachmentsQuery(Guid.NewGuid(), "552032534"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.not_connected");
    }

    [Fact]
    public async Task Handle_maps_attachments_to_dto()
    {
        Guid userId = ConnectedUser();
        StubAttachments(
            new("acte-1", AttachmentType.Acte, "Statuts à jour", new DateOnly(2024, 1, 15), 12345, false),
            new("bilan-2024", AttachmentType.Bilan, "Comptes 2024", new DateOnly(2025, 6, 30), 67890, true));

        Result<IReadOnlyList<CompanyAttachmentDto>> result = await CreateHandler()
            .Handle(new GetCompanyAttachmentsQuery(userId, "552032534"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Should().HaveCount(2);
        result.Value![0].Type.Should().Be("Acte");
        result.Value![0].Name.Should().Be("Statuts à jour");
        result.Value![0].IsConfidential.Should().BeFalse();
        result.Value![0].IsDownloadable.Should().BeTrue();
        result.Value![1].Type.Should().Be("Bilan");
        result.Value![1].IsConfidential.Should().BeTrue();
        result.Value![1].IsDownloadable.Should().BeFalse("pièce non publique");
    }

    [Theory]
    [InlineData(TypePersonne.Physique)]
    [InlineData(TypePersonne.Morale)]
    public async Task A_restricted_company_lists_its_attachments_with_neutral_labels_in_minimal_mode(TypePersonne type)
    {
        Guid userId = ConnectedUser();
        StubSheet(_companyProvider, Company(EiSiren, StatutDiffusion.Partielle, type));
        StubAttachments(
            new("acte-1", AttachmentType.Acte, $"{Sentinel}_statuts.pdf", new DateOnly(2024, 1, 15), 12345, false),
            new("bilan-1", AttachmentType.Bilan, "Comptes annuels complets", new DateOnly(2025, 6, 30), null, false));

        Result<IReadOnlyList<CompanyAttachmentDto>> result = await CreateHandler()
            .Handle(new GetCompanyAttachmentsQuery(userId, EiSiren.Value), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Select(a => (a.Id, a.Name, a.DepositedAt, a.IsDownloadable)).Should().Equal(
            ("acte-1", "Acte", new DateOnly(2024, 1, 15), false),
            ("bilan-1", "Comptes annuels", new DateOnly(2025, 6, 30), false));
    }

    [Fact]
    public async Task A_restricted_company_has_no_attachment_list_in_strict_mode()
    {
        Guid userId = ConnectedUser();
        StubSheet(_companyProvider, Company(PmSiren, StatutDiffusion.Partielle, TypePersonne.Morale));

        Result<IReadOnlyList<CompanyAttachmentDto>> result = await CreateHandler(DiffusionMode.Stricte)
            .Handle(new GetCompanyAttachmentsQuery(userId, PmSiren.Value), CancellationToken.None);

        result.Error!.Code.Should().Be("companies.diffusion_restreinte");
        await _companyProvider.DidNotReceive().GetAttachmentsAsync(
            Arg.Any<Siren>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failing_sheet_blocks_the_list()
    {
        // Fail-closed : sans fiche, pas de niveau de diffusion, donc pas de liste (SIREN inconnu → 404).
        Guid userId = ConnectedUser();
        _companyProvider.GetBySirenAsync(Arg.Any<Siren>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<UniteLegale>.Fail(CompanyErrors.NotFound(EiSiren)));

        Result<IReadOnlyList<CompanyAttachmentDto>> result = await CreateHandler()
            .Handle(new GetCompanyAttachmentsQuery(userId, EiSiren.Value), CancellationToken.None);

        result.Error!.Code.Should().Be("companies.not_found");
        await _companyProvider.DidNotReceive().GetAttachmentsAsync(
            Arg.Any<Siren>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>());
    }

    private Guid ConnectedUser()
    {
        Guid userId = Guid.NewGuid();
        _inpiCredentials.GetByUserIdAsync(new UserId(userId), Arg.Any<CancellationToken>())
            .Returns(InpiCredentials.Create(new UserId(userId), "u", "p", Now));
        return userId;
    }

    private void StubAttachments(params CompanyAttachment[] attachments) =>
        _companyProvider.GetAttachmentsAsync(Arg.Any<Siren>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<CompanyAttachment>>.Ok(attachments));
}
