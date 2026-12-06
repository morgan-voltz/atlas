using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Domain.Favorites;
using FluentAssertions;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Erreurs 500 évitables sur des chemins authentifiés : contraintes de la base violées de façon prévisible par une
/// requête légitime (<c>docs/17</c> §11). Chaque scénario répondait 500 avant correctif.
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

    private async Task<HttpClient> RegisterAndLoginAsync()
    {
        HttpClient client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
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
}
