using Atlas.Application.Downloads.DownloadBulkArchive;
using Atlas.Application.Downloads.PurgeExpiredBulkArchives;
using Atlas.Domain.Common;
using Atlas.Domain.Downloads;
using Atlas.Domain.Storage;
using Atlas.Domain.Users;
using Atlas.Shared.Result;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Atlas.Application.UnitTests.Downloads;

/// <summary>Purge des archives F-014 expirées (doc 04 §12.5) : elles contiennent des actes et comptes complets.</summary>
public class PurgeExpiredBulkArchivesHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private readonly IBulkDownloadJobRepository _jobs = Substitute.For<IBulkDownloadJobRepository>();
    private readonly IFileStorage _storage = Substitute.For<IFileStorage>();
    private readonly IDateTimeProvider _clock = Substitute.For<IDateTimeProvider>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();

    public PurgeExpiredBulkArchivesHandlerTests()
    {
        _clock.UtcNow.Returns(Now);
    }

    [Fact]
    public async Task Expired_archives_are_deleted_from_storage_and_forgotten()
    {
        BulkDownloadJob first = ReadyJob("bulk/a.zip");
        BulkDownloadJob second = ReadyJob("bulk/b.zip");
        _jobs.GetExpiredWithArchiveAsync(Now, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<BulkDownloadJob> { first, second });

        Result<int> result = await Handler().Handle(new PurgeExpiredBulkArchivesCommand(), CancellationToken.None);

        result.Value.Should().Be(2);
        await _storage.Received(1).DeleteAsync("bulk/a.zip", Arg.Any<CancellationToken>());
        await _storage.Received(1).DeleteAsync("bulk/b.zip", Arg.Any<CancellationToken>());
        first.ArchiveKey.Should().BeNull();
        second.ArchiveKey.Should().BeNull();
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_storage_failure_keeps_the_key_for_the_next_run_and_purges_the_others()
    {
        BulkDownloadJob failing = ReadyJob("bulk/a.zip");
        BulkDownloadJob ok = ReadyJob("bulk/b.zip");
        _jobs.GetExpiredWithArchiveAsync(Now, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<BulkDownloadJob> { failing, ok });
        _storage.DeleteAsync("bulk/a.zip", Arg.Any<CancellationToken>()).ThrowsAsync(new IOException("disque"));

        Result<int> result = await Handler().Handle(new PurgeExpiredBulkArchivesCommand(), CancellationToken.None);

        result.Value.Should().Be(1);
        failing.ArchiveKey.Should().Be("bulk/a.zip");
        ok.ArchiveKey.Should().BeNull();
    }

    [Fact]
    public async Task A_purged_archive_is_reported_expired_not_in_preparation()
    {
        BulkDownloadJob job = ReadyJob("bulk/a.zip");
        job.ForgetArchive();
        _jobs.GetByIdAsync(job.Id, Arg.Any<CancellationToken>()).Returns(job);

        Result<BulkArchiveContent> result = await new DownloadBulkArchiveHandler(_jobs, _storage, _clock)
            .Handle(new DownloadBulkArchiveQuery(job.UserId.Value, job.Id.Value), CancellationToken.None);

        result.Error!.Code.Should().Be("downloads.expired");
    }

    private PurgeExpiredBulkArchivesHandler Handler() =>
        new(_jobs, _storage, _clock, _unitOfWork, NullLogger<PurgeExpiredBulkArchivesHandler>.Instance);

    private static BulkDownloadJob ReadyJob(string key)
    {
        BulkDownloadJob job = BulkDownloadJob.Request(UserId.New(), ["552032534"], Now.AddDays(-2), TimeSpan.FromHours(24));
        job.MarkAsReady(key, Now.AddDays(-2));
        return job;
    }
}
