using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Application.Users.Privacy;
using Atlas.Domain.Favorites;
using Atlas.Domain.Notifications;
using Atlas.Domain.Users;
using Atlas.Shared.Result;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Erreurs 500 évitables sur des chemins authentifiés : contraintes de la base violées de façon prévisible par une
/// requête légitime (<c>docs/17</c> §12). Chaque scénario répondait 500 avant correctif.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class AvoidableServerErrorsTests(AtlasApiFactory factory)
{
    private const string Password = "super-long-password-avoidable";

    [Fact]
    public async Task Push_token_registered_by_another_account_is_transferred_to_the_signed_in_account()
    {
        // Même appareil (même token FCM), deux comptes successifs : Alice s'y connecte, puis Bob.
        // Avant correctif : le second POST insérait un doublon → violation de l'index unique sur le token → 500.
        string token = $"fcm-shared-{Guid.NewGuid():N}";
        HttpClient alice = await RegisterAndLoginAsync();
        HttpClient bob = await RegisterAndLoginAsync();

        Guid aliceDevice = await RegisterDeviceAsync(alice, token, "Pixel d'Alice");

        HttpResponseMessage transfer =
            await bob.PostAsJsonAsync("/devices", new { platform = "FcmAndroid", token, label = "Pixel de Bob" });

        // Réponse d'un premier enregistrement : rien ne révèle que le token était connu (ni l'ancien identifiant).
        transfer.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonElement body = await transfer.Content.ReadFromJsonAsync<JsonElement>();
        body.EnumerateObject().Select(property => property.Name).Should().Equal("id");
        Guid bobDevice = body.GetProperty("id").GetGuid();
        bobDevice.Should().NotBe(aliceDevice);

        // L'appareil ne reçoit plus les notifications d'Alice : son enregistrement a disparu…
        (await ListDevicesAsync(alice)).Should().BeEmpty();
        (await alice.DeleteAsync($"/devices/{aliceDevice}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // … et Bob voit son propre enregistrement, sans rien hériter de celui d'Alice.
        JsonElement[] bobDevices = await ListDevicesAsync(bob);
        bobDevices.Should().ContainSingle();
        bobDevices[0].GetProperty("id").GetGuid().Should().Be(bobDevice);
        bobDevices[0].GetProperty("label").GetString().Should().Be("Pixel de Bob");

        // Le même token renvoyé par Bob (refresh) reste un simple « touch » de son enregistrement.
        (await RegisterDeviceAsync(bob, token, "Pixel de Bob")).Should().Be(bobDevice);

        // Retour d'Alice sur l'appareil : le token lui est réattribué à son tour.
        Guid aliceAgain = await RegisterDeviceAsync(alice, token, label: null);
        aliceAgain.Should().NotBe(bobDevice).And.NotBe(aliceDevice);
        (await ListDevicesAsync(bob)).Should().BeEmpty();
        JsonElement[] aliceDevices = await ListDevicesAsync(alice);
        aliceDevices.Should().ContainSingle();
        aliceDevices[0].GetProperty("label").ValueKind
            .Should().Be(JsonValueKind.Null, "l'étiquette de Bob n'est pas reprise");
    }

    [Fact]
    public async Task Push_token_transfer_succeeds_when_the_previous_registration_vanishes_between_read_and_write()
    {
        // Course : le compte d'Alice est effacé (RGPD, cascade) juste après que le transfert a lu son enregistrement.
        // Supprimer l'entité lue ne touchait alors aucune ligne (DbUpdateConcurrencyException) et, la session de Bob
        // étant toujours valide, le filet RevokedSessionMiddleware relançait l'exception → 500. Idem si l'appareil est
        // retiré ou son token nettoyé entre-temps.
        var deletion = new PreviousOwnerDeletion();
        await using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                ServiceDescriptor original =
                    services.Single(descriptor => descriptor.ServiceType == typeof(IDeviceRegistrationRepository));
                services.Remove(original);
                services.AddScoped<IDeviceRegistrationRepository>(provider => new DeletingPreviousOwnerAfterRead(
                    (IDeviceRegistrationRepository)ActivatorUtilities.CreateInstance(
                        provider, original.ImplementationType!),
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    deletion));
            }));
        string token = $"fcm-race-{Guid.NewGuid():N}";
        HttpClient alice = await RegisterAndLoginAsync(host);
        HttpClient bob = await RegisterAndLoginAsync(host);
        await RegisterDeviceAsync(alice, token, "Pixel d'Alice");

        deletion.Arm();
        HttpResponseMessage transfer =
            await bob.PostAsJsonAsync("/devices", new { platform = "FcmAndroid", token, label = "Pixel de Bob" });

        deletion.Consumed.Should().BeTrue("le compte d'Alice doit avoir été effacé entre la lecture et l'écriture");
        transfer.StatusCode.Should().Be(HttpStatusCode.OK);
        Guid bobDevice = (await transfer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        JsonElement[] bobDevices = await ListDevicesAsync(bob);
        bobDevices.Should().ContainSingle();
        bobDevices[0].GetProperty("id").GetGuid().Should().Be(bobDevice);
    }

    [Fact]
    public async Task Trademark_favorite_with_a_deposit_number_longer_than_the_column_is_a_bad_request()
    {
        // La colonne deposit_number est un varchar(64) : au-delà, PostgreSQL refusait l'insertion (SQLSTATE 22001)
        // → 500. La saisie est désormais bornée en amont (400), comme le token push (audit Lot 4 — F1).
        HttpClient client = await RegisterAndLoginAsync();
        string tooLong = new('9', TrademarkFavorite.MaxDepositNumberLength + 1);
        string longest = new('8', TrademarkFavorite.MaxDepositNumberLength);

        HttpResponseMessage rejected =
            await client.PostAsJsonAsync("/favorites/trademarks", new { depositNumber = tooLong, name = "Atlas" });

        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/favorites/trademarks", new { depositNumber = longest, name = "Atlas" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    private static async Task<Guid> RegisterDeviceAsync(HttpClient client, string token, string? label)
    {
        HttpResponseMessage response =
            await client.PostAsJsonAsync("/devices", new { platform = "FcmAndroid", token, label });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement[]> ListDevicesAsync(HttpClient client)
    {
        HttpResponseMessage response = await client.GetAsync("/devices");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray()];
    }

    private async Task<HttpClient> RegisterAndLoginAsync(WebApplicationFactory<Program>? host = null)
    {
        HttpClient client = (host ?? factory).CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        string email = $"avoidable-{Guid.NewGuid():N}@example.com";

        (await client.PostAsJsonAsync("/auth/register", new { email, password = Password }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        Guid userId = factory.Emails.LastUserId;
        string verificationToken = Uri.EscapeDataString(factory.Emails.LastVerificationToken!);
        (await client.GetAsync($"/auth/verify-email?userId={userId}&token={verificationToken}"))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        HttpResponseMessage login = await client.PostAsJsonAsync("/auth/login", new { email, password = Password });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        string accessToken = (await login.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("accessToken").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    /// <summary>Déclencheur à un coup, armé juste avant la requête visée.</summary>
    private sealed class PreviousOwnerDeletion
    {
        private bool _armed;

        public bool Consumed { get; private set; }

        public void Arm() => _armed = true;

        public bool TryConsume()
        {
            if (!_armed || Consumed)
            {
                return false;
            }

            Consumed = true;
            return true;
        }
    }

    /// <summary>
    /// Double de test d'<see cref="IDeviceRegistrationRepository"/> : une fois armé, efface le compte qui détient le
    /// token juste après que <c>RegisterDeviceHandler</c> a lu son enregistrement — vraie
    /// <see cref="DeleteAccountCommand"/> dans sa propre portée (cascade), comme un <c>DELETE /account</c> concurrent.
    /// Le reste est délégué.
    /// </summary>
    private sealed class DeletingPreviousOwnerAfterRead(
        IDeviceRegistrationRepository inner,
        IServiceScopeFactory scopes,
        PreviousOwnerDeletion deletion) : IDeviceRegistrationRepository
    {
        public async Task<DeviceRegistration?> GetByTokenAsync(string token, CancellationToken ct = default)
        {
            DeviceRegistration? read = await inner.GetByTokenAsync(token, ct);
            if (read is not null && deletion.TryConsume())
            {
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                Result deleted = await scope.ServiceProvider.GetRequiredService<ISender>()
                    .Send(new DeleteAccountCommand(read.UserId.Value), ct);
                deleted.IsSuccess.Should().BeTrue();
            }

            return read;
        }

        public Task<DeviceRegistration?> GetByIdAsync(DeviceRegistrationId id, CancellationToken ct = default) =>
            inner.GetByIdAsync(id, ct);

        public Task<IReadOnlyList<DeviceRegistration>> GetByUserAsync(UserId userId, CancellationToken ct = default) =>
            inner.GetByUserAsync(userId, ct);

        public Task AddAsync(DeviceRegistration registration, CancellationToken ct = default) =>
            inner.AddAsync(registration, ct);

        public Task RemoveAsync(DeviceRegistration registration, CancellationToken ct = default) =>
            inner.RemoveAsync(registration, ct);

        public Task DeleteByTokenOfOtherUsersAsync(string token, UserId userId, CancellationToken ct = default) =>
            inner.DeleteByTokenOfOtherUsersAsync(token, userId, ct);
    }
}
