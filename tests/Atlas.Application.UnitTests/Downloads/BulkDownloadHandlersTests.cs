using Atlas.Application.Companies.Diffusion;
using Atlas.Application.Downloads.DownloadBulkArchive;
using Atlas.Application.Downloads.GetBulkDownload;
using Atlas.Application.Downloads.RequestBulkDownload;
using Atlas.Application.Downloads.RunBulkDownload;
using Atlas.Domain.Common;
using Atlas.Domain.Companies;
using Atlas.Domain.Companies.Attachments;
using Atlas.Domain.Downloads;
using Atlas.Domain.Inpi;
using Atlas.Domain.Security;
using Atlas.Domain.Storage;
using Atlas.Domain.Users;
using Atlas.Shared.Result;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using static Atlas.Application.UnitTests.Companies.Diffusion.DiffusionTestKit;

namespace Atlas.Application.UnitTests.Downloads;

public class BulkDownloadHandlersTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 28, 10, 0, 0, TimeSpan.Zero);

    // SIREN valides (passent le Luhn) : Carrefour, Air France, EDF.
    private const string Siren1 = "652014051";
    private const string Siren2 = "420495178";
    private const string Siren3 = "552081317";

    private readonly IBulkDownloadJobRepository _jobs = Substitute.For<IBulkDownloadJobRepository>();
    private readonly IFileStorage _storage = Substitute.For<IFileStorage>();
    private readonly IDateTimeProvider _clock = Substitute.For<IDateTimeProvider>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();

    public BulkDownloadHandlersTests()
    {
        _clock.UtcNow.Returns(Now);
    }

    // ── Request ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Request_returns_empty_sirens_when_list_is_empty()
    {
        var handler = new RequestBulkDownloadHandler(_jobs, _clock, _unitOfWork);

        Result<Guid> result = await handler.Handle(
            new RequestBulkDownloadCommand(Guid.NewGuid(), []),
            CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("downloads.empty_sirens");
    }

    [Fact]
    public async Task Request_returns_too_many_when_above_limit()
    {
        // 51 SIREN identiques : on dépasse MaxSirens (50). On vise downloads.too_many_sirens
        // sans déclencher le invalid_siren auparavant.
        IReadOnlyList<string> tooMany = Enumerable.Repeat(Siren1, BulkDownloadJob.MaxSirens + 1).ToArray();
        var handler = new RequestBulkDownloadHandler(_jobs, _clock, _unitOfWork);

        Result<Guid> result = await handler.Handle(
            new RequestBulkDownloadCommand(Guid.NewGuid(), tooMany),
            CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("downloads.too_many_sirens");
    }

    [Fact]
    public async Task Request_returns_invalid_siren_when_one_is_malformed()
    {
        var handler = new RequestBulkDownloadHandler(_jobs, _clock, _unitOfWork);

        Result<Guid> result = await handler.Handle(
            new RequestBulkDownloadCommand(Guid.NewGuid(), [Siren1, "ABCD"]),
            CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("downloads.invalid_siren");
        await _jobs.DidNotReceive().AddAsync(Arg.Any<BulkDownloadJob>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Request_creates_and_persists_job_on_success()
    {
        Guid userId = Guid.NewGuid();
        var handler = new RequestBulkDownloadHandler(_jobs, _clock, _unitOfWork);

        Result<Guid> result = await handler.Handle(
            new RequestBulkDownloadCommand(userId, [Siren1, Siren2, Siren3]),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().NotBe(Guid.Empty);
        await _jobs.Received(1).AddAsync(
            Arg.Is<BulkDownloadJob>(j =>
                j.UserId == new UserId(userId) &&
                j.Status == BulkDownloadStatus.Pending &&
                j.SirenList.Count == 3),
            Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    // ── Get ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Get_returns_not_found_when_job_missing()
    {
        var handler = new GetBulkDownloadHandler(_jobs);
        _jobs.GetByIdAsync(Arg.Any<BulkDownloadJobId>(), Arg.Any<CancellationToken>())
            .Returns((BulkDownloadJob?)null);

        Result<BulkDownloadJobDto> result = await handler.Handle(
            new GetBulkDownloadQuery(Guid.NewGuid(), Guid.NewGuid()),
            CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("downloads.not_found");
    }

    [Fact]
    public async Task Get_returns_not_found_when_owned_by_other_user()
    {
        Guid otherUser = Guid.NewGuid();
        BulkDownloadJob job = BulkDownloadJob.Request(
            new UserId(otherUser), [Siren1], Now, TimeSpan.FromHours(24));
        _jobs.GetByIdAsync(Arg.Any<BulkDownloadJobId>(), Arg.Any<CancellationToken>()).Returns(job);

        var handler = new GetBulkDownloadHandler(_jobs);

        Result<BulkDownloadJobDto> result = await handler.Handle(
            new GetBulkDownloadQuery(Guid.NewGuid(), job.Id.Value),
            CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("downloads.not_found");
    }

    [Fact]
    public async Task Get_returns_dto_when_owned_by_user()
    {
        Guid userId = Guid.NewGuid();
        BulkDownloadJob job = BulkDownloadJob.Request(
            new UserId(userId), [Siren1, Siren2], Now, TimeSpan.FromHours(24));
        _jobs.GetByIdAsync(Arg.Any<BulkDownloadJobId>(), Arg.Any<CancellationToken>()).Returns(job);

        var handler = new GetBulkDownloadHandler(_jobs);

        Result<BulkDownloadJobDto> result = await handler.Handle(
            new GetBulkDownloadQuery(userId, job.Id.Value),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Sirens.Should().BeEquivalentTo(new[] { Siren1, Siren2 });
        result.Value.Status.Should().Be("Pending");
    }

    // ── Download archive ────────────────────────────────────────────────────────

    [Fact]
    public async Task Download_returns_not_ready_when_status_is_pending()
    {
        Guid userId = Guid.NewGuid();
        BulkDownloadJob job = BulkDownloadJob.Request(
            new UserId(userId), [Siren1], Now, TimeSpan.FromHours(24));
        _jobs.GetByIdAsync(Arg.Any<BulkDownloadJobId>(), Arg.Any<CancellationToken>()).Returns(job);

        var handler = new DownloadBulkArchiveHandler(_jobs, _storage, _clock);

        Result<BulkArchiveContent> result = await handler.Handle(
            new DownloadBulkArchiveQuery(userId, job.Id.Value),
            CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("downloads.not_ready");
    }

    [Fact]
    public async Task Download_returns_expired_when_past_ttl()
    {
        Guid userId = Guid.NewGuid();
        BulkDownloadJob job = BulkDownloadJob.Request(
            new UserId(userId), [Siren1], Now, TimeSpan.FromHours(24));
        job.MarkAsReady("bulk/abc.zip", Now);
        _jobs.GetByIdAsync(Arg.Any<BulkDownloadJobId>(), Arg.Any<CancellationToken>()).Returns(job);
        _clock.UtcNow.Returns(Now.AddHours(48));

        var handler = new DownloadBulkArchiveHandler(_jobs, _storage, _clock);

        Result<BulkArchiveContent> result = await handler.Handle(
            new DownloadBulkArchiveQuery(userId, job.Id.Value),
            CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("downloads.expired");
    }

    [Fact]
    public async Task Download_returns_stream_when_ready_and_not_expired()
    {
        Guid userId = Guid.NewGuid();
        BulkDownloadJob job = BulkDownloadJob.Request(
            new UserId(userId), [Siren1], Now, TimeSpan.FromHours(24));
        job.MarkAsReady("bulk/abc.zip", Now);
        _jobs.GetByIdAsync(Arg.Any<BulkDownloadJobId>(), Arg.Any<CancellationToken>()).Returns(job);
        var fakeStream = new MemoryStream([0x50, 0x4B]); // "PK" : signature ZIP minimaliste
        _storage.OpenReadAsync("bulk/abc.zip", Arg.Any<CancellationToken>()).Returns(fakeStream);

        var handler = new DownloadBulkArchiveHandler(_jobs, _storage, _clock);

        Result<BulkArchiveContent> result = await handler.Handle(
            new DownloadBulkArchiveQuery(userId, job.Id.Value),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.FileName.Should().StartWith("atlas-bulk-").And.EndWith(".zip");
        result.Value.Stream.Should().BeSameAs(fakeStream);
    }

    // ── Run (job arrière-plan) ────────────────────────────────────────────────────

    [Fact]
    public async Task Run_builds_zip_via_temp_file_and_marks_job_ready()
    {
        // Couvre M4 : l'archive est construite sur un fichier temporaire puis streamée vers le storage.
        Guid userId = Guid.NewGuid();
        BulkDownloadJob job = BulkDownloadJob.Request(new UserId(userId), [Siren1], Now, TimeSpan.FromHours(24));
        _jobs.GetByIdAsync(Arg.Any<BulkDownloadJobId>(), Arg.Any<CancellationToken>()).Returns(job);

        var inpiCredentials = Substitute.For<IInpiCredentialsRepository>();
        inpiCredentials.GetByUserIdAsync(Arg.Any<UserId>(), Arg.Any<CancellationToken>())
            .Returns(InpiCredentials.Create(new UserId(userId), "enc-u", "enc-p", Now));
        var crypto = Substitute.For<ICryptoService>();
        crypto.Decrypt(Arg.Any<string>()).Returns("x");

        var companyProvider = ProviderWithDiffusibleSheets();
        var statuts = new CompanyAttachment("att-1", AttachmentType.Acte, "Statuts", null, null, IsConfidential: false);
        companyProvider.GetAttachmentsAsync(Arg.Any<Siren>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<CompanyAttachment>>.Ok(new List<CompanyAttachment> { statuts }));
        companyProvider.DownloadAttachmentAsync(Arg.Any<Siren>(), statuts, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<AttachmentContent>.Ok(
                new AttachmentContent(new MemoryStream([1, 2, 3, 4]), "application/pdf", "statuts.pdf")));

        Func<byte[]?> captured = CaptureSavedArchive();
        RunBulkDownloadHandler handler = CreateRunHandler(inpiCredentials, crypto, companyProvider);

        Result result = await handler.Handle(new RunBulkDownloadCommand(job.Id.Value), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        job.Status.Should().Be(BulkDownloadStatus.Ready);
        captured().Should().NotBeNull();
        captured()!.Length.Should().BeGreaterThan(0);
        // Signature ZIP « PK » : l'archive a bien été écrite sur le fichier temp puis lue pour l'upload.
        captured()![0].Should().Be(0x50);
        captured()![1].Should().Be(0x4B);
        await _storage.Received(1).SaveAsync(Arg.Any<string>(), Arg.Any<Stream>(), "application/zip", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Run_zips_public_actes_and_bilans_and_never_downloads_confidential_pieces()
    {
        // F-013/F-014 : chaque pièce est transmise au provider avec sa famille (route acte ≠ route bilan) ;
        // une pièce confidentielle (fail-safe) n'est jamais demandée ni archivée ; un échec unitaire n'arrête pas le job.
        Guid userId = Guid.NewGuid();
        BulkDownloadJob job = BulkDownloadJob.Request(new UserId(userId), [Siren1], Now, TimeSpan.FromHours(24));
        _jobs.GetByIdAsync(Arg.Any<BulkDownloadJobId>(), Arg.Any<CancellationToken>()).Returns(job);

        var inpiCredentials = Substitute.For<IInpiCredentialsRepository>();
        inpiCredentials.GetByUserIdAsync(Arg.Any<UserId>(), Arg.Any<CancellationToken>())
            .Returns(InpiCredentials.Create(new UserId(userId), "enc-u", "enc-p", Now));
        var crypto = Substitute.For<ICryptoService>();
        crypto.Decrypt(Arg.Any<string>()).Returns("x");

        var acte = new CompanyAttachment("acte-1", AttachmentType.Acte, "Statuts", null, null, IsConfidential: false);
        var bilan = new CompanyAttachment("bilan-1", AttachmentType.Bilan, "Comptes annuels", null, null, IsConfidential: false);
        var confidential = new CompanyAttachment("bilan-2", AttachmentType.Bilan, "Comptes annuels", null, null, IsConfidential: true);
        var missing = new CompanyAttachment("acte-2", AttachmentType.Acte, "PV", null, null, IsConfidential: false);

        var companyProvider = ProviderWithDiffusibleSheets();
        companyProvider.GetAttachmentsAsync(Arg.Any<Siren>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<CompanyAttachment>>.Ok(new List<CompanyAttachment> { acte, confidential, missing, bilan }));
        companyProvider.DownloadAttachmentAsync(Arg.Any<Siren>(), acte, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<AttachmentContent>.Ok(
                new AttachmentContent(new MemoryStream([1, 2]), "application/pdf", $"{Siren1}_acte_acte-1.pdf")));
        companyProvider.DownloadAttachmentAsync(Arg.Any<Siren>(), bilan, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<AttachmentContent>.Ok(
                new AttachmentContent(new MemoryStream([3, 4]), "application/pdf", $"{Siren1}_bilan_bilan-1.pdf")));
        companyProvider.DownloadAttachmentAsync(Arg.Any<Siren>(), missing, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<AttachmentContent>.Fail(AttachmentErrors.NotFound));

        Func<byte[]?> captured = CaptureSavedArchive();
        var logger = new CapturingLogger<RunBulkDownloadHandler>();
        RunBulkDownloadHandler handler = CreateRunHandler(inpiCredentials, crypto, companyProvider, logger);

        Result result = await handler.Handle(new RunBulkDownloadCommand(job.Id.Value), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        job.Status.Should().Be(BulkDownloadStatus.Ready);
        await companyProvider.DidNotReceive().DownloadAttachmentAsync(
            Arg.Any<Siren>(), confidential, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>());
        await companyProvider.Received(1).DownloadAttachmentAsync(
            Arg.Any<Siren>(), bilan, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>());

        ZipEntries(captured()).Should().BeEquivalentTo(
            $"{Siren1}/{Siren1}_acte_acte-1.pdf",
            $"{Siren1}/{Siren1}_bilan_bilan-1.pdf");

        // Traçabilité : la pièce en échec (avec son code) et le bilan du SIREN, pièces confidentielles comprises.
        logger.Messages(LogLevel.Warning).Should().ContainSingle(message =>
            message.Contains("acte-2", StringComparison.Ordinal)
            && message.Contains(Siren1, StringComparison.Ordinal)
            && message.Contains("companies.attachment_not_found", StringComparison.Ordinal));
        logger.Messages(LogLevel.Information).Should().Contain(
            $"Bulk download : SIREN {Siren1} — 2 pièce(s) archivée(s), 1 confidentielle(s) écartée(s), 1 en échec.");
    }

    [Fact]
    public async Task Run_keeps_going_when_a_piece_or_a_siren_throws()
    {
        // F-014 best-effort : une exception inattendue du provider (ex. délai INPI dépassé) n'écarte que la pièce ou
        // le SIREN concerné. Avant, elle faisait échouer tout le job et perdait les pièces déjà téléchargées.
        (BulkDownloadJob job, IInpiCredentialsRepository credentials, ICryptoService crypto) =
            ArrangeConnectedJob(Siren1, Siren2, Siren3);
        CompanyAttachment acteOk = Piece("acte-ok", AttachmentType.Acte);
        CompanyAttachment acteSlow = Piece("acte-lent", AttachmentType.Acte);
        CompanyAttachment bilanOk = Piece("bilan-ok", AttachmentType.Bilan);
        CompanyAttachment bilanSiren3 = Piece("bilan-3", AttachmentType.Bilan);

        var companyProvider = ProviderWithDiffusibleSheets();
        StubList(companyProvider, Siren1, acteOk, acteSlow, bilanOk);
        companyProvider.GetAttachmentsAsync(SirenIs(Siren2), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TimeoutException("liste INPI trop lente"));
        StubList(companyProvider, Siren3, bilanSiren3);
        StubPdf(companyProvider, acteOk);
        StubPdf(companyProvider, bilanOk);
        StubPdf(companyProvider, bilanSiren3);
        companyProvider.DownloadAttachmentAsync(Arg.Any<Siren>(), acteSlow, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TimeoutException("téléchargement INPI trop lent"));

        Func<byte[]?> captured = CaptureSavedArchive();
        var logger = new CapturingLogger<RunBulkDownloadHandler>();

        Result result = await CreateRunHandler(credentials, crypto, companyProvider, logger)
            .Handle(new RunBulkDownloadCommand(job.Id.Value), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        job.Status.Should().Be(BulkDownloadStatus.Ready);
        ZipEntries(captured()).Should().BeEquivalentTo(
            $"{Siren1}/acte-ok.pdf",
            $"{Siren1}/bilan-ok.pdf",
            $"{Siren3}/bilan-3.pdf");
        logger.Entries.Should().Contain(entry =>
            entry.Level == LogLevel.Warning && entry.Exception is TimeoutException
            && entry.Message.Contains("acte-lent", StringComparison.Ordinal));
        logger.Entries.Should().Contain(entry =>
            entry.Level == LogLevel.Warning && entry.Exception is TimeoutException
            && entry.Message.Contains(Siren2, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Run_marks_the_job_failed_when_failures_leave_nothing_to_archive()
    {
        // Une archive vide passerait pour « aucun document » alors que tout a échoué : le job passe Failed, avec la
        // première erreur métier (la plus explicite) dans son message.
        (BulkDownloadJob job, IInpiCredentialsRepository credentials, ICryptoService crypto) =
            ArrangeConnectedJob(Siren1, Siren2);
        CompanyAttachment acte = Piece("acte-1", AttachmentType.Acte);

        var companyProvider = ProviderWithDiffusibleSheets();
        companyProvider.GetAttachmentsAsync(SirenIs(Siren1), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<CompanyAttachment>>.Fail(InpiErrors.ApiAccessNotAllowed));
        StubList(companyProvider, Siren2, acte);
        companyProvider.DownloadAttachmentAsync(Arg.Any<Siren>(), acte, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<AttachmentContent>.Fail(InpiErrors.Unavailable));

        Result result = await CreateRunHandler(credentials, crypto, companyProvider)
            .Handle(new RunBulkDownloadCommand(job.Id.Value), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        job.Status.Should().Be(BulkDownloadStatus.Failed);
        job.ErrorMessage.Should().Be(
            "Aucun document n'a pu être téléchargé depuis l'INPI (2 échec(s)). " + InpiErrors.ApiAccessNotAllowed.Message);
        job.ArchiveKey.Should().BeNull();
        await _storage.DidNotReceive().SaveAsync(
            Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Run_stays_ready_with_an_empty_archive_when_every_piece_is_confidential()
    {
        // Rien en échec : l'archive vide est légitime (que des pièces non publiques), mais tracée — c'est aussi la
        // signature d'une valeur « confidentiality » réelle différente de la doc (règle fail-safe).
        (BulkDownloadJob job, IInpiCredentialsRepository credentials, ICryptoService crypto) = ArrangeConnectedJob(Siren1);
        var companyProvider = ProviderWithDiffusibleSheets();
        StubList(companyProvider, Siren1, Piece("bilan-1", AttachmentType.Bilan, confidential: true));

        Func<byte[]?> captured = CaptureSavedArchive();
        var logger = new CapturingLogger<RunBulkDownloadHandler>();

        Result result = await CreateRunHandler(credentials, crypto, companyProvider, logger)
            .Handle(new RunBulkDownloadCommand(job.Id.Value), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        job.Status.Should().Be(BulkDownloadStatus.Ready);
        ZipEntries(captured()).Should().BeEmpty();
        logger.Messages(LogLevel.Warning).Should().ContainSingle(message =>
            message.Contains("sans pièce publique", StringComparison.Ordinal)
            && message.Contains("1 pièce(s) confidentielle(s)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Run_does_not_swallow_the_cancellation_of_the_job()
    {
        // Le garde-fou par pièce ne doit pas transformer l'annulation du job (arrêt du serveur) en simple échec.
        (BulkDownloadJob job, IInpiCredentialsRepository credentials, ICryptoService crypto) = ArrangeConnectedJob(Siren1);
        CompanyAttachment acte = Piece("acte-1", AttachmentType.Acte);
        var companyProvider = ProviderWithDiffusibleSheets();
        StubList(companyProvider, Siren1, acte);
        using var cancellation = new CancellationTokenSource();
        companyProvider.DownloadAttachmentAsync(Arg.Any<Siren>(), acte, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cancellation.Cancel();
                return Task.FromCanceled<Result<AttachmentContent>>(cancellation.Token);
            });

        Func<Task> run = () => CreateRunHandler(credentials, crypto, companyProvider)
            .Handle(new RunBulkDownloadCommand(job.Id.Value), cancellation.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        job.Status.Should().Be(BulkDownloadStatus.Running);
        await _storage.DidNotReceive().SaveAsync(
            Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    // ── Run : politique de diffusion (doc 04 §12.5) ─────────────────────────────────────

    [Theory]
    [InlineData(TypePersonne.Physique)]
    [InlineData(TypePersonne.Morale)]
    public async Task Run_excludes_a_restricted_siren_without_listing_or_downloading_and_explains_it(TypePersonne type)
    {
        (BulkDownloadJob job, IInpiCredentialsRepository credentials, ICryptoService crypto) =
            ArrangeConnectedJob(Siren1, EiSiren.Value);
        CompanyAttachment acte = Piece("acte-1", AttachmentType.Acte);
        ICompanyDataProvider companyProvider = ProviderWithDiffusibleSheets();
        StubSheet(companyProvider, Company(EiSiren, StatutDiffusion.Partielle, type));
        StubList(companyProvider, Siren1, acte);
        StubPdf(companyProvider, acte);
        Func<byte[]?> captured = CaptureSavedArchive();
        var logger = new CapturingLogger<RunBulkDownloadHandler>();

        Result result = await CreateRunHandler(credentials, crypto, companyProvider, logger)
            .Handle(new RunBulkDownloadCommand(job.Id.Value), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        job.Status.Should().Be(BulkDownloadStatus.Ready);
        await companyProvider.DidNotReceive().GetAttachmentsAsync(
            SirenIs(EiSiren.Value), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>());
        await companyProvider.DidNotReceive().DownloadAttachmentAsync(
            SirenIs(EiSiren.Value), Arg.Any<CompanyAttachment>(), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>());
        ZipEntries(captured()).Should().BeEquivalentTo($"{Siren1}/acte-1.pdf", "LISEZMOI.txt");
        string notice = ZipText(captured(), "LISEZMOI.txt");
        notice.Should().Contain($"{EiSiren.Value} : documents non inclus — diffusion restreinte")
            .And.NotContain(Sentinel)
            .And.NotContain("seul le SIREN", "une personne morale restreinte garde son nom en mode minimal");
        logger.Messages(LogLevel.Warning).Should().Contain(message => message.Contains(EiSiren.Value, StringComparison.Ordinal));
        logger.Entries.Should().NotContain(entry => entry.Message.Contains(Sentinel, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Run_with_only_restricted_sirens_is_ready_with_the_notice_only()
    {
        (BulkDownloadJob job, IInpiCredentialsRepository credentials, ICryptoService crypto) =
            ArrangeConnectedJob(EiSiren.Value, PmSiren.Value);
        ICompanyDataProvider companyProvider = ProviderWithDiffusibleSheets();
        StubSheet(companyProvider, Company(EiSiren, StatutDiffusion.Partielle, TypePersonne.Physique));
        StubSheet(companyProvider, Company(PmSiren, StatutDiffusion.Inconnu, TypePersonne.Morale));
        Func<byte[]?> captured = CaptureSavedArchive();

        Result result = await CreateRunHandler(credentials, crypto, companyProvider, mode: DiffusionMode.Stricte)
            .Handle(new RunBulkDownloadCommand(job.Id.Value), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        job.Status.Should().Be(BulkDownloadStatus.Ready, "une exclusion n'est pas une panne");
        ZipEntries(captured()).Should().Equal("LISEZMOI.txt");
        ZipText(captured(), "LISEZMOI.txt").Should().Contain(EiSiren.Value).And.Contain(PmSiren.Value);
    }

    [Fact]
    public async Task Run_excludes_an_unknown_siren_and_counts_an_unavailable_sheet_as_a_failure()
    {
        (BulkDownloadJob job, IInpiCredentialsRepository credentials, ICryptoService crypto) =
            ArrangeConnectedJob(Siren1, Siren2);
        ICompanyDataProvider companyProvider = ProviderWithDiffusibleSheets();
        companyProvider.GetBySirenAsync(SirenIs(Siren1), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<UniteLegale>.Fail(CompanyErrors.NotFound(Siren.Create(Siren1).Value)));
        companyProvider.GetBySirenAsync(SirenIs(Siren2), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<UniteLegale>.Fail(InpiErrors.Unavailable));
        Func<byte[]?> captured = CaptureSavedArchive();

        Result result = await CreateRunHandler(credentials, crypto, companyProvider)
            .Handle(new RunBulkDownloadCommand(job.Id.Value), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        job.Status.Should().Be(BulkDownloadStatus.Failed, "rien d'archivé et une fiche indisponible");
        job.ErrorMessage.Should().Contain(InpiErrors.Unavailable.Message);
        captured().Should().BeNull();
    }

    private static string ZipText(byte[]? archive, string entryName)
    {
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(archive!));
        using var reader = new StreamReader(zip.GetEntry(entryName)!.Open());
        return reader.ReadToEnd();
    }

    private (BulkDownloadJob Job, IInpiCredentialsRepository Credentials, ICryptoService Crypto) ArrangeConnectedJob(
        params string[] sirens)
    {
        Guid userId = Guid.NewGuid();
        BulkDownloadJob job = BulkDownloadJob.Request(new UserId(userId), sirens, Now, TimeSpan.FromHours(24));
        _jobs.GetByIdAsync(Arg.Any<BulkDownloadJobId>(), Arg.Any<CancellationToken>()).Returns(job);

        var inpiCredentials = Substitute.For<IInpiCredentialsRepository>();
        inpiCredentials.GetByUserIdAsync(Arg.Any<UserId>(), Arg.Any<CancellationToken>())
            .Returns(InpiCredentials.Create(new UserId(userId), "enc-u", "enc-p", Now));
        var crypto = Substitute.For<ICryptoService>();
        crypto.Decrypt(Arg.Any<string>()).Returns("x");
        return (job, inpiCredentials, crypto);
    }

    private static CompanyAttachment Piece(string id, AttachmentType type, bool confidential = false) =>
        new(id, type, id, null, null, confidential);

    private static Siren SirenIs(string value) => Arg.Is<Siren>(siren => siren.Value == value);

    private static void StubList(ICompanyDataProvider provider, string siren, params CompanyAttachment[] attachments) =>
        provider.GetAttachmentsAsync(SirenIs(siren), Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<CompanyAttachment>>.Ok(attachments));

    /// <summary>Le provider sert la pièce sous le nom <c>{id}.pdf</c>.</summary>
    private static void StubPdf(ICompanyDataProvider provider, CompanyAttachment attachment) =>
        provider.DownloadAttachmentAsync(Arg.Any<Siren>(), attachment, Arg.Any<InpiAccessCredentials>(), Arg.Any<CancellationToken>())
            .Returns(_ => Result<AttachmentContent>.Ok(
                new AttachmentContent(new MemoryStream([0x25, 0x50]), "application/pdf", $"{attachment.Id}.pdf")));

    private static List<string> ZipEntries(byte[]? archive)
    {
        archive.Should().NotBeNull("l'archive doit avoir été transmise au stockage");
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(archive!));
        return zip.Entries.Select(entry => entry.FullName).ToList();
    }

    private RunBulkDownloadHandler CreateRunHandler(
        IInpiCredentialsRepository inpiCredentials,
        ICryptoService crypto,
        ICompanyDataProvider companyProvider,
        ILogger<RunBulkDownloadHandler>? logger = null,
        DiffusionMode mode = DiffusionMode.Minimale) =>
        new(_jobs, inpiCredentials, crypto, Reader(companyProvider, mode), _storage, _clock, _unitOfWork,
            logger ?? NullLogger<RunBulkDownloadHandler>.Instance);

    /// <summary>Logger de test : capture niveau, message formaté et exception.</summary>
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IEnumerable<string> Messages(LogLevel level) =>
            Entries.Where(entry => entry.Level == level).Select(entry => entry.Message);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }

    /// <summary>Capture le contenu de l'archive passée au storage (lue au moment de l'appel, avant fermeture du temp).</summary>
    private Func<byte[]?> CaptureSavedArchive()
    {
        byte[]? captured = null;
        _storage.When(s => s.SaveAsync(Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                Stream stream = ci.ArgAt<Stream>(1);
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                captured = ms.ToArray();
            });
        return () => captured;
    }
}
