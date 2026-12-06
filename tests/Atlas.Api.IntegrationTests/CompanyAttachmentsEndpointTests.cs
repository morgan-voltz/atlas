using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// F-013 de bout en bout sur l'API HTTP réelle (INPI simulé par WireMock) : le client ne transmet que l'id
/// d'une pièce ; l'API résout sa famille dans la liste INPI pour appeler la route documentée
/// (<c>/actes/{id}/download</c> ou <c>/bilans/{id}/download</c>), refuse les pièces non publiques (403) et
/// les ids absents de la liste du SIREN (404).
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class CompanyAttachmentsEndpointTests(AtlasApiFactory factory)
{
    private const string Password = "super-long-password-123";

    // SIREN distinct des autres scénarios de la collection (WireMock partagé).
    private const string Siren = "652014051";
    private const string ActeId = "acte-0001";
    private const string BilanId = "bilan-0001";
    private const string ConfidentialBilanId = "bilan-0002";

    private static readonly byte[] PdfBytes = Encoding.ASCII.GetBytes("%PDF-1.7\n%atlas-test\n%%EOF");

    private const string AttachmentsJson = """
    {
      "actes": [
        { "id": "acte-0001", "siren": "652014051", "dateDepot": "2026-08-13", "confidentiality": "Public",
          "deleted": false, "typeDocument": "PJ_25", "libelle": "Copie des statuts mis à jour" }
      ],
      "bilans": [
        { "id": "bilan-0001", "siren": "652014051", "dateDepot": "2026-05-27", "confidentiality": "Public",
          "deleted": false, "dateCloture": "2025-12-31", "typeBilan": "C" },
        { "id": "bilan-0002", "siren": "652014051", "dateDepot": "2025-06-30", "confidentiality": "Confidentiel",
          "deleted": false, "dateCloture": "2024-12-31", "typeBilan": "S" }
      ],
      "bilansSaisis": []
    }
    """;

    [Fact]
    public async Task Attachments_are_listed_then_downloaded_through_the_documented_inpi_routes()
    {
        HttpClient client = await CreateClientWithInpiConnectedAsync();
        StubInpiAttachments();

        // Liste : libellés et confidentialité issus des champs documentés (libelle, typeBilan, confidentiality).
        JsonElement list = await client.GetFromJsonAsync<JsonElement>($"/companies/{Siren}/attachments");
        list.EnumerateArray().Select(item => (
                item.GetProperty("id").GetString(),
                item.GetProperty("type").GetString(),
                item.GetProperty("name").GetString(),
                item.GetProperty("isConfidential").GetBoolean()))
            .Should().Equal(
                (ActeId, "Acte", "Copie des statuts mis à jour", false),
                (BilanId, "Bilan", "Comptes annuels complets — exercice clos le 31/12/2025", false),
                (ConfidentialBilanId, "Bilan", "Comptes annuels simplifiés — exercice clos le 31/12/2024", true));

        // Acte → /actes/{id}/download ; bilan → /bilans/{id}/download.
        await AssertPdfDownloadAsync(client, ActeId, $"{Siren}_acte_2026-08-13_{ActeId}.pdf");
        await AssertPdfDownloadAsync(client, BilanId, $"{Siren}_bilan_2026-05-27_{BilanId}.pdf");
        InpiRequestCount($"/actes/{ActeId}/download").Should().Be(1);
        InpiRequestCount($"/bilans/{BilanId}/download").Should().Be(1);
        // La route companies/<siren>/attachments/<id>/download n'existe pas côté INPI (404 constaté en réel).
        factory.Inpi.LogEntries.Should().NotContain(entry =>
            entry.RequestMessage!.Path.StartsWith($"/companies/{Siren}/attachments/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_confidential_attachment_is_refused_with_403_and_never_requested_from_the_inpi()
    {
        HttpClient client = await CreateClientWithInpiConnectedAsync();
        StubInpiAttachments();

        HttpResponseMessage response =
            await client.GetAsync($"/companies/{Siren}/attachments/{ConfidentialBilanId}/download");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()
            .Should().Be("companies.attachment_confidential");
        InpiRequestCount($"/bilans/{ConfidentialBilanId}/download").Should().Be(0);
    }

    [Fact]
    public async Task An_id_absent_from_the_company_list_is_refused_with_404()
    {
        HttpClient client = await CreateClientWithInpiConnectedAsync();
        StubInpiAttachments();

        HttpResponseMessage response = await client.GetAsync($"/companies/{Siren}/attachments/not-listed/download");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()
            .Should().Be("companies.attachment_not_found");
        InpiRequestCount("/actes/not-listed/download").Should().Be(0);
        InpiRequestCount("/bilans/not-listed/download").Should().Be(0);
    }

    private static async Task AssertPdfDownloadAsync(HttpClient client, string attachmentId, string expectedFileName)
    {
        HttpResponseMessage response = await client.GetAsync($"/companies/{Siren}/attachments/{attachmentId}/download");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/pdf");
        response.Content.Headers.ContentDisposition!.FileName.Should().Be(expectedFileName);
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(PdfBytes);
    }

    private void StubInpiAttachments()
    {
        factory.Inpi
            .Given(Request.Create().WithPath($"/companies/{Siren}/attachments").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(AttachmentsJson));

        foreach (string path in new[] { $"/actes/{ActeId}/download", $"/bilans/{BilanId}/download", $"/bilans/{ConfidentialBilanId}/download" })
        {
            factory.Inpi
                .Given(Request.Create().WithPath(path).UsingGet())
                .RespondWith(Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/pdf")
                    .WithBody(PdfBytes));
        }
    }

    private int InpiRequestCount(string path) =>
        factory.Inpi.LogEntries.Count(entry => entry.RequestMessage?.Path == path);

    /// <summary>Inscription → vérification → connexion → liaison d'un compte INPI (WireMock simule /sso/login).</summary>
    private async Task<HttpClient> CreateClientWithInpiConnectedAsync()
    {
        HttpClient client = factory.CreateClient();
        string email = $"f013-{Guid.NewGuid():N}@example.com";

        (await client.PostAsJsonAsync("/auth/register", new { email, password = Password }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        string token = Uri.EscapeDataString(factory.Emails.LastVerificationToken!);
        (await client.GetAsync($"/auth/verify-email?userId={factory.Emails.LastUserId}&token={token}"))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        HttpResponseMessage login = await client.PostAsJsonAsync("/auth/login", new { email, password = Password });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        string accessToken = (await login.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("accessToken").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        factory.Inpi
            .Given(Request.Create().WithPath("/sso/login").UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody("""{"token":"rne-token"}"""));
        (await client.PostAsJsonAsync("/inpi/connection", new { username = "f013-inpi-user", password = "inpi-pass" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        return client;
    }
}
