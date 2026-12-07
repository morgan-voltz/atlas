using Atlas.Application.Companies.Diffusion;
using Atlas.Application.Companies.DownloadCompanyAttachment;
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

public class DownloadCompanyAttachmentHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 29, 12, 0, 0, TimeSpan.Zero);
    private const string Siren = "552032534";

    private static readonly CompanyAttachment PublicActe =
        new("acte-1", AttachmentType.Acte, "Copie des statuts mis à jour", new DateOnly(2026, 8, 13), null, false);

    private static readonly CompanyAttachment PublicBilan =
        new("bilan-1", AttachmentType.Bilan, "Comptes annuels complets", new DateOnly(2026, 5, 27), null, false);

    private static readonly CompanyAttachment ConfidentialBilan =
        new("bilan-conf", AttachmentType.Bilan, "Comptes annuels simplifiés", new DateOnly(2025, 6, 30), null, true);

    private readonly IInpiCredentialsRepository _inpiCredentials = Substitute.For<IInpiCredentialsRepository>();
    private readonly ICryptoService _crypto = Substitute.For<ICryptoService>();
    // Fiches diffusibles par défaut : chaque test qui vise une entité restreinte surcharge la fiche de son SIREN.
    private readonly ICompanyDataProvider _companyProvider = ProviderWithDiffusibleSheets();

    public DownloadCompanyAttachmentHandlerTests()
    {
        _crypto.Decrypt(Arg.Any<string>()).Returns(ci => ci.ArgAt<string>(0) + "-dec");
    }

    private DownloadCompanyAttachmentHandler CreateHandler(DiffusionMode mode = DiffusionMode.Minimale) =>
        new(_inpiCredentials, _crypto, Reader(_companyProvider, mode));

    [Theory]
    [InlineData(DiffusionMode.Minimale, StatutDiffusion.Partielle, TypePersonne.Physique)]
    [InlineData(DiffusionMode.Minimale, StatutDiffusion.Partielle, TypePersonne.Morale)]
    [InlineData(DiffusionMode.Minimale, StatutDiffusion.Inconnu, TypePersonne.Morale)]
    [InlineData(DiffusionMode.Stricte, StatutDiffusion.Partielle, TypePersonne.Physique)]
    [InlineData(DiffusionMode.Stricte, StatutDiffusion.Inconnu, TypePersonne.Morale)]
    public async Task Handle_refuses_any_download_for_a_restricted_company_before_any_list_or_download(
        DiffusionMode mode, StatutDiffusion statut, TypePersonne type)
    {
        // Un PDF déposé (statuts, comptes) ne se caviarde pas : refus en 403, aucun appel de liste ni de pièce.
        Guid userId = ConnectedUser();
        StubSheet(_companyProvider, Company(Atlas.Domain.Companies.Siren.Create(Siren).Value, statut, type));
        StubAttachments(PublicActe);

        Result<AttachmentContent> result = await CreateHandler(mode)
            .Handle(new DownloadCompanyAttachmentQuery(userId, Siren, "acte-1"), CancellationToken.None);

        result.Error!.Code.Should().Be("companies.diffusion_restreinte");
        await _companyProvider.DidNotReceive().GetAttachmentsAsync(
            Arg.Any<Siren>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>());
        await AssertNothingDownloaded();
    }

    [Fact]
    public async Task Handle_returns_not_found_when_the_company_is_unknown()
    {
        Guid userId = ConnectedUser();
        Siren siren = Atlas.Domain.Companies.Siren.Create(Siren).Value;
        _companyProvider.GetBySirenAsync(siren, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<UniteLegale>.Fail(CompanyErrors.NotFound(siren)));

        Result<AttachmentContent> result = await CreateHandler()
            .Handle(new DownloadCompanyAttachmentQuery(userId, Siren, "acte-1"), CancellationToken.None);

        result.Error!.Code.Should().Be("companies.not_found");
        await AssertNothingDownloaded();
    }

    [Fact]
    public async Task Handle_returns_invalid_siren_when_format_wrong()
    {
        Result<AttachmentContent> result = await CreateHandler()
            .Handle(new DownloadCompanyAttachmentQuery(Guid.NewGuid(), "ABC", "doc-1"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("companies.invalid_siren");
    }

    [Fact]
    public async Task Handle_returns_attachment_not_found_when_attachmentId_empty()
    {
        Result<AttachmentContent> result = await CreateHandler()
            .Handle(new DownloadCompanyAttachmentQuery(Guid.NewGuid(), Siren, ""), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("companies.attachment_not_found");
    }

    [Fact]
    public async Task Handle_returns_not_connected_when_no_inpi_credentials()
    {
        _inpiCredentials.GetByUserIdAsync(Arg.Any<UserId>(), Arg.Any<CancellationToken>())
            .Returns((InpiCredentials?)null);

        Result<AttachmentContent> result = await CreateHandler()
            .Handle(new DownloadCompanyAttachmentQuery(Guid.NewGuid(), Siren, "doc-1"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.not_connected");
    }

    [Fact]
    public async Task Handle_downloads_an_acte_resolved_from_the_company_list()
    {
        Guid userId = ConnectedUser();
        StubAttachments(PublicActe, PublicBilan);
        var contentStream = new MemoryStream([0x25, 0x50, 0x44, 0x46]); // "%PDF"
        _companyProvider.DownloadAttachmentAsync(
                Arg.Any<Siren>(), PublicActe, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<AttachmentContent>.Ok(
                new AttachmentContent(contentStream, "application/pdf", "552032534_acte_2026-08-13_acte-1.pdf")));

        Result<AttachmentContent> result = await CreateHandler()
            .Handle(new DownloadCompanyAttachmentQuery(userId, Siren, "acte-1"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.ContentType.Should().Be("application/pdf");
        result.Value!.FileName.Should().Be("552032534_acte_2026-08-13_acte-1.pdf");
        // La pièce est résolue dans la liste du SIREN demandé (garde-fou anti-proxy), et seulement elle.
        await _companyProvider.Received(1).GetAttachmentsAsync(
            Arg.Is<Siren>(s => s.Value == Siren), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>());
        await _companyProvider.Received(1).DownloadAttachmentAsync(
            Arg.Is<Siren>(s => s.Value == Siren),
            Arg.Is<CompanyAttachment>(a => a.Id == "acte-1" && a.Type == AttachmentType.Acte),
            Arg.Any<InpiAccessCredentials>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_never_resolves_the_id_in_the_list_of_another_company()
    {
        // L'id appartient à une autre entreprise : seule la liste du SIREN demandé fait foi → 404, aucun proxy.
        Guid userId = ConnectedUser();
        const string otherSiren = "652014051";
        StubAttachments(); // liste vide pour le SIREN demandé
        _companyProvider.GetAttachmentsAsync(
                Arg.Is<Siren>(s => s.Value == otherSiren), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<CompanyAttachment>>.Ok([PublicActe]));

        Result<AttachmentContent> result = await CreateHandler()
            .Handle(new DownloadCompanyAttachmentQuery(userId, Siren, "acte-1"), CancellationToken.None);

        result.Error!.Code.Should().Be("companies.attachment_not_found");
        await AssertNothingDownloaded();
    }

    [Fact]
    public async Task Handle_passes_the_bilan_type_resolved_server_side_to_the_provider()
    {
        // Le client ne fournit que l'id : la famille (qui choisit la route INPI) vient de la liste source.
        Guid userId = ConnectedUser();
        StubAttachments(PublicActe, PublicBilan);
        _companyProvider.DownloadAttachmentAsync(
                Arg.Any<Siren>(), Arg.Any<CompanyAttachment>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<AttachmentContent>.Ok(
                new AttachmentContent(new MemoryStream([1]), "application/pdf", "bilan.pdf")));

        Result<AttachmentContent> result = await CreateHandler()
            .Handle(new DownloadCompanyAttachmentQuery(userId, Siren, "  bilan-1 "), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _companyProvider.Received(1).DownloadAttachmentAsync(
            Arg.Any<Siren>(),
            Arg.Is<CompanyAttachment>(a => a.Id == "bilan-1" && a.Type == AttachmentType.Bilan),
            Arg.Any<InpiAccessCredentials>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_refuses_a_confidential_attachment_without_downloading_it()
    {
        Guid userId = ConnectedUser();
        StubAttachments(PublicActe, ConfidentialBilan);

        Result<AttachmentContent> result = await CreateHandler()
            .Handle(new DownloadCompanyAttachmentQuery(userId, Siren, "bilan-conf"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("companies.attachment_confidential");
        await AssertNothingDownloaded();
    }

    [Fact]
    public async Task Handle_returns_not_found_when_the_id_is_not_listed_for_this_siren()
    {
        // Un id inconnu, supprimé à la source, ou appartenant à une autre entreprise n'est jamais proxifié.
        Guid userId = ConnectedUser();
        StubAttachments(PublicActe);

        Result<AttachmentContent> result = await CreateHandler()
            .Handle(new DownloadCompanyAttachmentQuery(userId, Siren, "id-of-another-company"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("companies.attachment_not_found");
        await AssertNothingDownloaded();
    }

    [Fact]
    public async Task Handle_matches_the_attachment_id_case_sensitively()
    {
        Guid userId = ConnectedUser();
        StubAttachments(PublicActe);

        Result<AttachmentContent> result = await CreateHandler()
            .Handle(new DownloadCompanyAttachmentQuery(userId, Siren, "ACTE-1"), CancellationToken.None);

        result.Error!.Code.Should().Be("companies.attachment_not_found");
        await AssertNothingDownloaded();
    }

    [Fact]
    public async Task Handle_propagates_a_failure_of_the_attachment_list()
    {
        Guid userId = ConnectedUser();
        _companyProvider.GetAttachmentsAsync(Arg.Any<Siren>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<CompanyAttachment>>.Fail(InpiErrors.Unavailable));

        Result<AttachmentContent> result = await CreateHandler()
            .Handle(new DownloadCompanyAttachmentQuery(userId, Siren, "acte-1"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("inpi.unavailable");
        await AssertNothingDownloaded();
    }

    [Fact]
    public async Task Handle_propagates_a_download_failure_from_the_provider()
    {
        Guid userId = ConnectedUser();
        StubAttachments(PublicActe);
        _companyProvider.DownloadAttachmentAsync(
                Arg.Any<Siren>(), Arg.Any<CompanyAttachment>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<AttachmentContent>.Fail(AttachmentErrors.NotFound));

        Result<AttachmentContent> result = await CreateHandler()
            .Handle(new DownloadCompanyAttachmentQuery(userId, Siren, "acte-1"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("companies.attachment_not_found");
    }

    private Guid ConnectedUser()
    {
        Guid userId = Guid.NewGuid();
        _inpiCredentials.GetByUserIdAsync(new UserId(userId), Arg.Any<CancellationToken>())
            .Returns(InpiCredentials.Create(new UserId(userId), "u", "p", Now));
        return userId;
    }

    /// <summary>Liste des pièces du SIREN <see cref="Siren"/> uniquement : un handler qui lirait la liste d'un autre
    /// SIREN n'obtiendrait rien (garde-fou anti-proxy vérifié par chaque test).</summary>
    private void StubAttachments(params CompanyAttachment[] attachments) =>
        _companyProvider.GetAttachmentsAsync(
                Arg.Is<Siren>(s => s.Value == Siren), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<CompanyAttachment>>.Ok(attachments));

    private async Task AssertNothingDownloaded() =>
        await _companyProvider.DidNotReceive().DownloadAttachmentAsync(
            Arg.Any<Siren>(), Arg.Any<CompanyAttachment>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>());
}
