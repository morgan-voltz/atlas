using Atlas.Domain.Downloads;
using Atlas.Domain.Users;
using Atlas.Infrastructure.Persistence.Repositories;
using FluentAssertions;

namespace Atlas.Infrastructure.Persistence.IntegrationTests;

/// <summary>Sélection des archives F-014 à purger (expirées et encore référencées), sur PostgreSQL réel.</summary>
[Collection(PostgresCollection.Name)]
public sealed class BulkArchivePurgeQueryTests(PostgresFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Only_expired_jobs_that_still_reference_an_archive_are_selected()
    {
        User user = NewUser();
        BulkDownloadJob expired = Job(user.Id, requestedAt: Now.AddDays(-2), key: "bulk/expired.zip");
        BulkDownloadJob alive = Job(user.Id, requestedAt: Now.AddHours(-1), key: "bulk/alive.zip");
        BulkDownloadJob alreadyPurged = Job(user.Id, requestedAt: Now.AddDays(-3), key: "bulk/purged.zip");
        alreadyPurged.ForgetArchive();
        BulkDownloadJob pending = BulkDownloadJob.Request(user.Id, ["552032534"], Now.AddDays(-5), TimeSpan.FromHours(24));

        await using (AtlasDbContext seed = fixture.CreateContext())
        {
            await seed.Users.AddAsync(user);
            await seed.BulkDownloadJobs.AddRangeAsync(expired, alive, alreadyPurged, pending);
            await seed.SaveChangesAsync();
        }

        await using AtlasDbContext context = fixture.CreateContext();
        IReadOnlyList<BulkDownloadJob> selected =
            await new BulkDownloadJobRepository(context).GetExpiredWithArchiveAsync(Now, max: 1000);

        BulkDownloadJobId[] mine = [expired.Id, alive.Id, alreadyPurged.Id, pending.Id];
        selected.Where(job => mine.Contains(job.Id)).Select(job => job.Id).Should().Equal(expired.Id);
    }

    private static BulkDownloadJob Job(UserId userId, DateTimeOffset requestedAt, string key)
    {
        BulkDownloadJob job = BulkDownloadJob.Request(userId, ["552032534"], requestedAt, TimeSpan.FromHours(24));
        job.MarkAsReady(key, requestedAt);
        return job;
    }

    private static User NewUser()
    {
        EmailAddress email = EmailAddress.Create($"purge-{Guid.NewGuid():N}@example.com").Value!;
        User user = User.Register(UserId.New(), email, PasswordHash.FromHash("hash"), "tok", Now, TimeSpan.FromHours(24));
        user.ConfirmEmail("tok", Now);
        return user;
    }
}
