using Atlas.Domain.Common;
using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Users;
using Atlas.Domain.Users.Events;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using NSubstitute;

namespace Atlas.Infrastructure.Persistence.IntegrationTests;

/// <summary>
/// <see cref="IUnitOfWork.TrySaveChangesAsync"/> (<c>docs/17</c> §16) contre PostgreSQL réel : une violation d'index
/// unique <b>attendue</b> par l'appelant est rendue sous forme de règle du domaine, sans rien écrire ni rien laisser en
/// attente ; toute autre erreur — règle non attendue, index inconnu (clé primaire), clé étrangère, échec d'un
/// gestionnaire d'événement après l'écriture — est relancée telle quelle. La table des index est exhaustive.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class UniqueConstraintViolationTests(PostgresFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private static readonly Siren Taken = Siren.Create("552032534").Value;

    private static readonly Siren Other = Siren.Create("652014051").Value;

    [Fact]
    public async Task Every_unique_index_of_the_migrated_schema_is_mapped_and_every_rule_has_its_index()
    {
        // Index uniques réellement créés par les migrations (contraintes UNIQUE comprises), clés primaires exclues.
        await using AtlasDbContext context = fixture.CreateContext();
        List<string> uniqueIndexes = await context.Database.SqlQueryRaw<string>(
                """
                SELECT index_class.relname AS "Value"
                FROM pg_index AS idx
                JOIN pg_class AS index_class ON index_class.oid = idx.indexrelid
                JOIN pg_namespace AS ns ON ns.oid = index_class.relnamespace
                WHERE ns.nspname = 'public' AND idx.indisunique AND NOT idx.indisprimary
                """)
            .ToListAsync();

        uniqueIndexes.Should().BeEquivalentTo(
            UniqueConstraintViolations.ByIndexName.Keys,
            "tout index unique doit être rattaché à une UniqueConstraint (et décider comment ses courses sont "
            + "traduites, docs/17 §16), et toute entrée de la table doit désigner un index existant");
        UniqueConstraintViolations.ByIndexName.Values.Should().OnlyHaveUniqueItems()
            .And.BeEquivalentTo(Enum.GetValues<UniqueConstraint>(), "chaque règle du domaine a exactement un index");
    }

    [Fact]
    public async Task An_expected_violation_is_returned_and_nothing_is_written_nor_left_pending()
    {
        User user = await InsertUserAsync();
        await InsertFavoriteAsync(user.Id, Taken);

        await using AtlasDbContext context = fixture.CreateContext();
        await context.CompanyFavorites.AddAsync(CompanyFavorite.Mark(user.Id, Other, "Sans conflit", Now));
        await context.CompanyFavorites.AddAsync(CompanyFavorite.Mark(user.Id, Taken, "Doublon", Now));

        UniqueConstraint? violated =
            await context.TrySaveChangesAsync([UniqueConstraint.CompanyFavoriteUserSiren]);

        violated.Should().Be(UniqueConstraint.CompanyFavoriteUserSiren);
        (await CountFavoritesAsync(user.Id)).Should().Be(1, "l'enregistrement est atomique : rien n'est écrit");
        context.ChangeTracker.Entries()
            .Should().NotContain(
                entry => entry.State != EntityState.Unchanged, "les écritures refusées sont abandonnées");

        // Le contexte reste utilisable : l'enregistrement suivant ne retente pas les écritures abandonnées.
        await context.CompanyFavorites.AddAsync(CompanyFavorite.Mark(user.Id, Other, "Second essai", Now));
        (await context.TrySaveChangesAsync([UniqueConstraint.CompanyFavoriteUserSiren])).Should().BeNull();
        (await CountFavoritesAsync(user.Id)).Should().Be(2);
    }

    [Fact]
    public async Task A_violation_of_a_rule_the_caller_does_not_expect_is_rethrown_unchanged()
    {
        User user = await InsertUserAsync();
        await InsertFavoriteAsync(user.Id, Taken);

        UniqueConstraint[][] expectations = [[UniqueConstraint.VeillePackCode], []];
        foreach (UniqueConstraint[] expected in expectations)
        {
            await using AtlasDbContext context = fixture.CreateContext();
            await context.CompanyFavorites.AddAsync(CompanyFavorite.Mark(user.Id, Taken, "Doublon", Now));

            Func<Task> save = () => context.TrySaveChangesAsync(expected);

            (await save.Should().ThrowAsync<DbUpdateException>())
                .WithInnerException<PostgresException>()
                .Which.Should().Match<PostgresException>(postgres =>
                    postgres.SqlState == PostgresErrorCodes.UniqueViolation
                    && postgres.ConstraintName == "IX_company_favorites_user_id_siren");
            context.ChangeTracker.Entries().Should().Contain(
                entry => entry.State == EntityState.Added,
                "comme SaveChangesAsync, un échec non traduit laisse les écritures en attente");
        }
    }

    [Fact]
    public async Task A_primary_key_violation_is_rethrown_even_when_every_rule_is_expected()
    {
        // Index inconnu de la table (clé primaire) : jamais traduit, même si l'appelant attend toutes les règles.
        User user = await InsertUserAsync();
        RefreshTokenId id = RefreshTokenId.New();
        await using (AtlasDbContext first = fixture.CreateContext())
        {
            await first.RefreshTokens.AddAsync(NewRefreshToken(id, user.Id));
            await first.SaveChangesAsync();
        }

        await using AtlasDbContext context = fixture.CreateContext();
        await context.RefreshTokens.AddAsync(NewRefreshToken(id, user.Id));

        Func<Task> save = () => context.TrySaveChangesAsync(Enum.GetValues<UniqueConstraint>());

        (await save.Should().ThrowAsync<DbUpdateException>())
            .WithInnerException<PostgresException>()
            .Which.ConstraintName.Should().Be("PK_refresh_tokens");
    }

    [Fact]
    public async Task A_foreign_key_violation_is_rethrown_even_when_every_rule_is_expected()
    {
        // Compte inexistant (supprimé entre-temps) : le filet RevokedSessionMiddleware doit toujours voir ce 23503.
        await using AtlasDbContext context = fixture.CreateContext();
        await context.CompanyFavorites.AddAsync(CompanyFavorite.Mark(UserId.New(), Taken, "Orphelin", Now));

        Func<Task> save = () => context.TrySaveChangesAsync(Enum.GetValues<UniqueConstraint>());

        (await save.Should().ThrowAsync<DbUpdateException>())
            .WithInnerException<PostgresException>()
            .Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
    }

    [Fact]
    public async Task Domain_events_are_published_only_when_the_write_succeeds()
    {
        User existing = await InsertUserAsync();
        IPublisher publisher = Substitute.For<IPublisher>();
        await using AtlasDbContext context = CreateContext(publisher);

        // Même email qu'un compte existant : refus attendu, événement d'inscription jamais publié.
        await context.Users.AddAsync(NewUser(existing.Email));
        (await context.TrySaveChangesAsync([UniqueConstraint.UserEmail])).Should().Be(UniqueConstraint.UserEmail);
        await publisher.DidNotReceiveWithAnyArgs().Publish(Arg.Any<INotification>(), Arg.Any<CancellationToken>());

        EmailAddress fresh = NewEmail();
        await context.Users.AddAsync(NewUser(fresh));
        (await context.TrySaveChangesAsync([UniqueConstraint.UserEmail])).Should().BeNull();
        await publisher.Received(1).Publish(
            Arg.Is<UserRegisteredDomainEvent>(domainEvent => domainEvent.Email == fresh),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_violation_raised_after_the_write_by_an_event_handler_is_not_taken_for_a_refusal_of_this_save()
    {
        // Un gestionnaire d'événement qui enregistre à son tour et échoue sur un index unique, pourtant attendu par
        // l'appelant : l'écriture de cet enregistrement-ci a réussi, l'erreur est relancée, rien n'est « traduit ».
        await using AtlasDbContext context = CreateContext(new FailingPublisher(UniqueViolation("IX_users_email")));
        User user = NewUser(NewEmail());
        await context.Users.AddAsync(user);

        Func<Task> save = () => context.TrySaveChangesAsync([UniqueConstraint.UserEmail]);

        await save.Should().ThrowAsync<DbUpdateException>();
        await using AtlasDbContext reader = fixture.CreateContext();
        (await reader.Users.CountAsync(candidate => candidate.Id == user.Id)).Should().Be(1);
    }

    [Fact]
    public async Task A_translated_violation_is_logged_once_with_the_index_and_the_rule_only()
    {
        User user = await InsertUserAsync();
        await InsertFavoriteAsync(user.Id, Taken);
        var logger = new CapturingLogger();
        await using AtlasDbContext context = CreateContext(publisher: null, logger);
        await context.CompanyFavorites.AddAsync(CompanyFavorite.Mark(user.Id, Taken, "Raison sociale", Now));

        await context.TrySaveChangesAsync([UniqueConstraint.CompanyFavoriteUserSiren]);

        logger.Entries.Should().ContainSingle();
        (LogLevel level, string message) = logger.Entries[0];
        level.Should().Be(LogLevel.Information);
        message.Should().Contain("IX_company_favorites_user_id_siren").And.Contain("CompanyFavoriteUserSiren");
        message.Should().NotContain(Taken.Value, "aucune valeur n'est journalisée")
            .And.NotContain(user.Id.Value.ToString());
    }

    // ---- Reconnaissance de la violation (exceptions construites, sans base) ----

    [Theory]
    [InlineData("IX_veille_pack_code", PostgresErrorCodes.UniqueViolation, true)]
    [InlineData("IX_users_email", PostgresErrorCodes.UniqueViolation, true)]
    [InlineData("PK_veille_pack", PostgresErrorCodes.UniqueViolation, false)]
    [InlineData("IX_inconnu", PostgresErrorCodes.UniqueViolation, false)]
    [InlineData("IX_veille_pack_code", PostgresErrorCodes.ForeignKeyViolation, false)]
    [InlineData(null, PostgresErrorCodes.UniqueViolation, false)]
    public void Only_a_unique_violation_of_a_mapped_index_is_recognised(string? index, string sqlState, bool recognised)
    {
        var exception = new DbUpdateException("Échec simulé.", Postgres(sqlState, index));

        bool resolved =
            UniqueConstraintViolations.TryResolve(exception, out UniqueConstraint constraint, out string name);

        resolved.Should().Be(recognised);
        if (recognised)
        {
            constraint.Should().Be(UniqueConstraintViolations.ByIndexName[index!]);
            name.Should().Be(index);
        }
    }

    [Fact]
    public void A_violation_wrapped_deeper_is_recognised_and_a_save_failure_without_provider_error_is_not()
    {
        var wrapped = new DbUpdateException(
            "Échec simulé.",
            new InvalidOperationException("Enveloppe.", UniqueViolation("IX_device_registrations_token")));
        UniqueConstraintViolations.TryResolve(wrapped, out UniqueConstraint constraint, out _).Should().BeTrue();
        constraint.Should().Be(UniqueConstraint.DeviceRegistrationToken);

        UniqueConstraintViolations.TryResolve(new DbUpdateConcurrencyException("Aucune ligne touchée."), out _, out _)
            .Should().BeFalse();
    }

    // ---- Aides ----

    private AtlasDbContext CreateContext(IPublisher? publisher, ILogger<AtlasDbContext>? logger = null)
    {
        DbContextOptions<AtlasDbContext> options = new DbContextOptionsBuilder<AtlasDbContext>()
            .UseNpgsql(fixture.GetConnectionString())
            .Options;
        return new AtlasDbContext(options, publisher, logger);
    }

    private static EmailAddress NewEmail() =>
        EmailAddress.Create($"unique-{Guid.NewGuid():N}@example.com").Value!;

    private static User NewUser(EmailAddress email) =>
        User.Register(UserId.New(), email, PasswordHash.FromHash("argon2-hash"), "tok", Now, TimeSpan.FromHours(24));

    // Empreinte distincte à chaque appel : seule la clé primaire (identifiant imposé) peut entrer en conflit.
    private static RefreshToken NewRefreshToken(RefreshTokenId id, UserId userId) =>
        RefreshToken.Issue(id, userId, $"hash-{Guid.NewGuid():N}", Now, TimeSpan.FromDays(1));

    private async Task<User> InsertUserAsync()
    {
        User user = NewUser(NewEmail());
        await using AtlasDbContext context = fixture.CreateContext();
        await context.Users.AddAsync(user);
        await context.SaveChangesAsync();
        return user;
    }

    private async Task InsertFavoriteAsync(UserId userId, Siren siren)
    {
        await using AtlasDbContext context = fixture.CreateContext();
        await context.CompanyFavorites.AddAsync(CompanyFavorite.Mark(userId, siren, "Existant", Now));
        await context.SaveChangesAsync();
    }

    private async Task<int> CountFavoritesAsync(UserId userId)
    {
        await using AtlasDbContext context = fixture.CreateContext();
        return await context.CompanyFavorites.CountAsync(favorite => favorite.UserId == userId);
    }

    private static PostgresException UniqueViolation(string index) =>
        Postgres(PostgresErrorCodes.UniqueViolation, index);

    private static PostgresException Postgres(string sqlState, string? constraintName) =>
        new(
            messageText: "violation simulée",
            severity: "ERROR",
            invariantSeverity: "ERROR",
            sqlState: sqlState,
            constraintName: constraintName);

    /// <summary>Publication qui échoue comme un gestionnaire d'événement dont l'écriture viole un index.</summary>
    private sealed class FailingPublisher(PostgresException failure) : IPublisher
    {
        public Task Publish(object notification, CancellationToken cancellationToken = default) =>
            Task.FromException(new DbUpdateException("Échec simulé du gestionnaire.", failure));

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification =>
            Task.FromException(new DbUpdateException("Échec simulé du gestionnaire.", failure));
    }

    private sealed class CapturingLogger : ILogger<AtlasDbContext>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
