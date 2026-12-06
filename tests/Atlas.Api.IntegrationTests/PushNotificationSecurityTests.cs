using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Atlas.Domain.Notifications;
using Atlas.Domain.Users;
using Atlas.Infrastructure.Persistence;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Sécurité des notifications push (F-020, <c>docs/17</c> §14), sur l'hôte réel de l'API : validation des tokens à
/// l'enregistrement (<c>POST /devices</c>), puis diffusion de bout en bout avec FCM, APNs et WNS configurés ensemble et
/// les services push simulés par WireMock. <b>Aucune requête ne quitte la machine</b> : dans l'hôte de diffusion, le
/// gestionnaire primaire de <i>tous</i> les clients HTTP est remplacé, après leur propre configuration, par un relais
/// vers WireMock qui bloque tout hôte autre que ceux des services push simulés.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class PushNotificationSecurityTests(AtlasApiFactory factory) : IDisposable
{
    private const string Password = "super-long-password-push-security";
    private const string FcmProjectId = "atlas-e2e";
    private const string FcmBearer = "fcm-bearer-e2e-0f3c";
    private const string WnsBearer = "wns-bearer-e2e-7a1d";
    private const string WnsClientSecret = "wns-client-secret-e2e-52be";

    private readonly WireMockServer _pushServices = WireMockServer.Start();

    public void Dispose() => _pushServices.Stop();

    [Fact]
    public async Task Registering_a_wns_channel_outside_the_official_wns_domain_is_a_bad_request()
    {
        // SSRF : avant correctif, toute URL absolue était acceptée comme ChannelUri, puis recevait le toast ET le
        // jeton d'accès WNS du serveur (« Authorization: Bearer … ») dès que WNS était configuré.
        HttpClient client = await RegisterAndLoginAsync(factory);
        string[] rejected =
        [
            "http://169.254.169.254/latest/meta-data/iam/security-credentials/",
            "https://169.254.169.254/latest/meta-data/?token=AwYAAAB",
            "https://127.0.0.1/?token=AwYAAAB",
            "https://[::1]/?token=AwYAAAB",
            "https://10.0.0.12:8443/?token=AwYAAAB",
            "https://atlas-postgres/?token=AwYAAAB",
            "https://wns.example.com/?token=AwYAAAB",
            "https://db5.notify.windows.com.attacker.example/?token=AwYAAAB",
            "https://attackernotify.windows.com/?token=AwYAAAB",
            "https://db5.notify.windows.com@attacker.example/?token=AwYAAAB",
            "https://user:secret@db5.notify.windows.com/?token=AwYAAAB",
            "http://db5.notify.windows.com/?token=AwYAAAB",
            "https://db5.notify.windows.com:8443/?token=AwYAAAB",
            "not-a-uri",
            "https://db5p.n\u043Etify.windows.com/?token=AwYAAAB", // homographe (« о » cyrillique)
            "https://\uFF44\uFF42\uFF15\uFF50.notify.windows.com/?token=AwYAAAB", // pleine chasse
        ];

        var accepted = new List<string>();
        foreach (string channelUri in rejected)
        {
            HttpResponseMessage response = await client.PostAsJsonAsync(
                "/devices", new { platform = "WindowsWns", token = channelUri, label = "PC" });
            if (response.StatusCode != HttpStatusCode.BadRequest)
            {
                accepted.Add($"{channelUri} → {(int)response.StatusCode}");
            }
        }

        accepted.Should().BeEmpty("seul un ChannelUri https du domaine notify.windows.com est un canal WNS");
        (await ListDevicesAsync(client)).Should().BeEmpty();
    }

    [Fact]
    public async Task Registering_a_wns_channel_whose_host_idna_rejects_is_a_validation_error_not_a_server_error()
    {
        // Constat de revue (docs/17 §14) : Uri accepte ces hôtes Unicode, mais Uri.IdnHost lève UriFormatException ; lue
        // sans précaution par la règle WNS (validateur), la requête répondait 500 au lieu de 400 validation.failed.
        HttpClient client = await RegisterAndLoginAsync(factory);
        string[] idnaRejected =
        [
            "https://a\u200Db.notify.windows.com/?token=AwYAAAB", // U+200D (ZWJ)
            "https://db5p.notify.windows.com\uFF0Fattacker.example/?token=AwYAAAB", // « ／ » pleine chasse
            "https://evil.com\uFF0F.notify.windows.com/?token=AwYAAAB",
            "https://x.notify.windows\u2025com/?token=AwYAAAB", // « ‥ »
        ];

        var unexpected = new List<string>();
        foreach (string channelUri in idnaRejected)
        {
            HttpResponseMessage response = await client.PostAsJsonAsync(
                "/devices", new { platform = "WindowsWns", token = channelUri, label = "PC" });
            string body = await response.Content.ReadAsStringAsync();
            if (response.StatusCode != HttpStatusCode.BadRequest || !IsValidationErrorOnToken(body))
            {
                unexpected.Add($"{Uri.EscapeDataString(channelUri)} → {(int)response.StatusCode} {body}");
            }
        }

        unexpected.Should().BeEmpty("un token mal formé est une erreur de validation sur Token, jamais une erreur 500");
        (await ListDevicesAsync(client)).Should().BeEmpty();
    }

    private static bool IsValidationErrorOnToken(string body)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;
            return root.TryGetProperty("code", out JsonElement code) && code.GetString() == "validation.failed"
                && root.TryGetProperty("errors", out JsonElement errors) && errors.TryGetProperty("Token", out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    [Fact]
    public async Task Registering_an_official_wns_channel_or_a_hexadecimal_apns_token_succeeds()
    {
        HttpClient client = await RegisterAndLoginAsync(factory);

        (await client.PostAsJsonAsync("/devices", new
        {
            platform = "WindowsWns",
            token = $"https://wns2-by3p.notify.windows.com/w/?token=AwYAAAB{Guid.NewGuid():N}",
            label = "PC",
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/devices", new { platform = "ApnsIos", token = NewApnsToken(), label = "iPhone" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await ListDevicesAsync(client)).Should().HaveCount(2);
    }

    [Fact]
    public async Task Registering_a_non_hexadecimal_apns_token_is_a_bad_request()
    {
        // Le token APNs est inséré dans le chemin de la requête (/3/device/{token}) : un « token » contenant « / », « ? »
        // ou « .. » réécrivait l'URL envoyée à Apple avec le jeton fournisseur du serveur.
        HttpClient client = await RegisterAndLoginAsync(factory);

        foreach (string token in new[] { "../../../3/device/x", "abc/def", "tok-ios", NewApnsToken() + "?x=1" })
        {
            (await client.PostAsJsonAsync("/devices", new { platform = "ApnsIos", token, label = "iPhone" }))
                .StatusCode.Should().Be(HttpStatusCode.BadRequest, $"« {token} » n'est pas un token APNs");
        }
    }

    [Fact]
    public async Task Dispatch_reaches_every_configured_platform_with_its_own_credentials_and_never_logs_device_tokens()
    {
        var outbound = new ConcurrentQueue<OutboundRequest>();
        using var logs = new CapturingLoggerProvider();
        StubPushServices();

        await using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
        {
            ConfigureAllPushPlatforms(builder);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IHttpMessageHandlerBuilderFilter>(
                    new RelayAllOutboundToWireMock(new Uri(_pushServices.Url!), outbound));
                services.AddSingleton<ILoggerFactory>(_ => LoggerFactory.Create(logging =>
                    logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs)));
            });
        });

        // Un compte, un appareil valide par plateforme…
        HttpClient client = await RegisterAndLoginAsync(host);
        var userId = new UserId(factory.Emails.LastUserId);
        string fcmToken = $"fcm-e2e-{Guid.NewGuid():N}";
        string apnsToken = NewApnsToken();
        string wnsChannelToken = $"AwYAAAB{Guid.NewGuid():N}";
        string wnsChannelUri = $"https://db5p.notify.windows.com/?token={wnsChannelToken}";
        await RegisterDeviceAsync(client, "FcmAndroid", fcmToken);
        await RegisterDeviceAsync(client, "ApnsIos", apnsToken);
        await RegisterDeviceAsync(client, "WindowsWns", wnsChannelUri);

        // … et trois lignes héritées d'avant la validation (aucune migration) : un « ChannelUri » vers les métadonnées
        // cloud, un ChannelUri dont l'hôte Unicode fait lever Uri.IdnHost (constat de revue : il bloquait toute la
        // diffusion WNS du compte, sans jamais être purgé) et un « token » APNs qui réécrit le chemin de la requête
        // envoyée à Apple.
        const string LegacySsrfChannel = "http://169.254.169.254/latest/meta-data/?token=legacy-wns-secret";
        const string LegacyIdnaChannel = "https://a\u200Db.notify.windows.com/?token=legacy-idna-secret";
        const string LegacyApnsToken = "../../../legacy-apns-secret";
        Guid legacyWnsId = await InsertLegacyDeviceAsync(host, userId, DevicePlatform.WindowsWns, LegacySsrfChannel);
        Guid legacyIdnaId = await InsertLegacyDeviceAsync(host, userId, DevicePlatform.WindowsWns, LegacyIdnaChannel);
        Guid legacyApnsId = await InsertLegacyDeviceAsync(host, userId, DevicePlatform.ApnsIos, LegacyApnsToken);

        logs.Clear();
        outbound.Clear();
        using (IServiceScope scope = host.Services.CreateScope())
        {
            INotificationDispatcher dispatcher = scope.ServiceProvider.GetRequiredService<INotificationDispatcher>();
            await dispatcher.DispatchAsync(
                userId,
                new NotificationPayload(
                    "Mise à jour de RENAULT",
                    "1 changement détecté : adresse.",
                    new Dictionary<string, string> { ["type"] = "favorite-change", ["siren"] = "441639465" }),
                CancellationToken.None);
        }

        OutboundRequest[] sent = [.. outbound];
        OutboundRequest[] pushes = sent.Where(request => !IsTokenEndpoint(request.Uri)).ToArray();
        string apnsJwt = pushes.FirstOrDefault(request => request.Uri.IdnHost == "api.push.apple.com")?.Authorization
            ?? "<jeton APNs non émis>";
        CapturedLog[] captured = [.. logs.Entries];
        string[] secrets =
        [
            fcmToken, apnsToken, wnsChannelUri, wnsChannelToken, LegacySsrfChannel, "legacy-wns-secret",
            LegacyIdnaChannel, "legacy-idna-secret", "legacy-apns-secret", FcmBearer, WnsBearer, WnsClientSecret,
            apnsJwt.Replace("bearer ", string.Empty, StringComparison.Ordinal),
        ];

        using (new AssertionScope())
        {
            // 1. Chaque plateforme reçoit son envoi, sur son hôte officiel, avec ses propres identifiants (avant correctif :
            //    clients HTTP homonymes → l'envoi FCM partait vers api.push.apple.com avec le jeton OAuth Google ;
            //    diffusion parallèle sur le même DbContext → APNs et WNS en échec).
            pushes.Should().ContainSingle(request => request.Uri.IdnHost == "fcm.googleapis.com"
                && request.Uri.AbsolutePath == $"/v1/projects/{FcmProjectId}/messages:send"
                && request.Authorization == $"Bearer {FcmBearer}");
            pushes.Should().ContainSingle(request => request.Uri.IdnHost == "api.push.apple.com"
                && request.Uri.AbsolutePath == $"/3/device/{apnsToken}"
                && request.Authorization!.StartsWith("bearer ", StringComparison.Ordinal));
            pushes.Should().ContainSingle(request => request.Uri.AbsoluteUri == wnsChannelUri
                && request.Authorization == $"Bearer {WnsBearer}");
            pushes.Should().HaveCount(3, "un envoi par appareil valide, aucun vers les lignes héritées");

            // 2. Jamais un identifiant vers un autre hôte que le sien ; jamais de requête vers une adresse interne.
            sent.Where(request => request.Authorization?.Contains(FcmBearer, StringComparison.Ordinal) == true)
                .Should().OnlyContain(request => request.Uri.IdnHost == "fcm.googleapis.com");
            sent.Where(request => request.Authorization?.Contains(WnsBearer, StringComparison.Ordinal) == true)
                .Should().OnlyContain(request => request.Uri.IdnHost.EndsWith(".notify.windows.com", StringComparison.Ordinal));
            sent.Where(request => request.Authorization == apnsJwt)
                .Should().OnlyContain(request => request.Uri.IdnHost == "api.push.apple.com");
            sent.Should().NotContain(request => request.Uri.Host == "169.254.169.254");
            sent.Should().NotContain(request => request.Uri.AbsoluteUri.Contains("legacy", StringComparison.Ordinal));

            // 3. Les lignes héritées invalides sont retirées sans envoi ; les appareils valides restent enregistrés (avant
            //    correctif, l'envoi FCM mal routé recevait un 404 du service simulé et le dispatcher supprimait
            //    l'appareil Android).
            List<DeviceRegistration> remaining = await ListDeviceRowsAsync(host, userId);
            remaining.Select(device => device.Id.Value).Should().NotContain(new[] { legacyWnsId, legacyIdnaId, legacyApnsId });
            string[] remainingDevices = remaining.Select(device => $"{device.Platform} {device.Token}").ToArray();
            remainingDevices.Should().BeEquivalentTo(
                new[] { $"FcmAndroid {fcmToken}", $"ApnsIos {apnsToken}", $"WindowsWns {wnsChannelUri}" },
                "restent enregistrés : {0}",
                string.Join(" | ", remainingDevices));

            // 4. Aucun échec de dispatcher (exception de concurrence EF Core avant correctif ; UriFormatException du
            //    pré-contrôle WNS sur la ligne héritée à hôte Unicode, avant le correctif de revue).
            captured.Where(entry => entry.Level is LogLevel.Error or LogLevel.Critical)
                .Select(entry => $"{entry.Category} : {entry.Message}")
                .Should().BeEmpty("la diffusion ne doit échouer sur aucune plateforme");

            // 5. Aucun token d'appareil, ChannelUri ni identifiant dans les journaux (messages, portées, exceptions),
            //    à tous les niveaux, Trace compris. Le secret n'est cité dans le message d'échec que par son début.
            captured
                .SelectMany(entry => secrets
                    .Where(secret => entry.Text.Contains(secret, StringComparison.Ordinal))
                    .Select(secret => $"« {secret[..Math.Min(secret.Length, 24)]}… » dans [{entry.Level}] {entry.Category}"))
                .Distinct()
                .Should().BeEmpty("aucun secret d'appareil ni identifiant de service push ne doit être journalisé");
        }
    }

    [Fact]
    public async Task Push_http_clients_do_not_follow_redirects()
    {
        // Une redirection 307/308 réémet le corps de la requête — ici l'assertion JWT signée de l'échange de jeton FCM ;
        // pour WNS, le secret client ; pour un envoi, le toast — vers une destination que rien n'a vérifiée (.NET ne
        // retire que l'en-tête Authorization). Les clients du push ne suivent aucune redirection. Le jeton n'est pas
        // obtenu, donc rien ne part vers fcm.googleapis.com ; la destination de la redirection ne répond rien d'utile
        // (404) pour qu'une régression ne puisse pas non plus déclencher d'envoi réel.
        using WireMockServer elsewhere = WireMockServer.Start();
        _pushServices.Given(Request.Create().WithPath("/token").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(307).WithHeader("Location", $"{elsewhere.Url}/collect"));

        await using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
        {
            using RSA serviceAccountKey = RSA.Create(2048);
            builder.UseSetting("Fcm:ProjectId", FcmProjectId);
            builder.UseSetting("Fcm:ServiceAccountJson", JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["client_email"] = "push-e2e@atlas-e2e.iam.gserviceaccount.com",
                ["private_key"] = serviceAccountKey.ExportPkcs8PrivateKeyPem(),
                ["token_uri"] = $"{_pushServices.Url}/token",
            }));
        });
        HttpClient client = await RegisterAndLoginAsync(host);
        var userId = new UserId(factory.Emails.LastUserId);
        await RegisterDeviceAsync(client, "FcmAndroid", $"fcm-redirect-{Guid.NewGuid():N}");

        using (IServiceScope scope = host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<INotificationDispatcher>().DispatchAsync(
                userId,
                new NotificationPayload("Titre", "Corps", new Dictionary<string, string>()),
                CancellationToken.None);
        }

        _pushServices.LogEntries.Should().ContainSingle(entry => entry.RequestMessage!.Path == "/token");
        elsewhere.LogEntries.Should().BeEmpty("la redirection n'est pas suivie : l'assertion signée ne part pas ailleurs");
    }

    private void StubPushServices()
    {
        _pushServices.Given(Request.Create().WithPath("/oauth2.googleapis.com/token").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json")
                .WithBody($$"""{"access_token":"{{FcmBearer}}","expires_in":3600,"token_type":"Bearer"}"""));
        _pushServices.Given(Request.Create().WithPath("/login.live.com/accesstoken.srf").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json")
                .WithBody($$"""{"access_token":"{{WnsBearer}}","expires_in":86400,"token_type":"bearer"}"""));
        _pushServices.Given(Request.Create().WithPath($"/fcm.googleapis.com/v1/projects/{FcmProjectId}/messages:send").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json")
                .WithBody($$"""{"name":"projects/{{FcmProjectId}}/messages/1"}"""));
        _pushServices.Given(Request.Create().WithPath("/api.push.apple.com/3/device/*").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200));
        _pushServices.Given(Request.Create().WithPath("/*.notify.windows.com/*").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200));
    }

    private static void ConfigureAllPushPlatforms(IWebHostBuilder builder)
    {
        using RSA serviceAccountKey = RSA.Create(2048);
        using ECDsa apnsKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        builder.UseSetting("Fcm:ProjectId", FcmProjectId);
        builder.UseSetting("Fcm:ServiceAccountJson", JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["client_email"] = "push-e2e@atlas-e2e.iam.gserviceaccount.com",
            ["private_key"] = serviceAccountKey.ExportPkcs8PrivateKeyPem(),
            ["token_uri"] = "https://oauth2.googleapis.com/token",
        }));
        builder.UseSetting("Apns:TeamId", "TEAME2E123");
        builder.UseSetting("Apns:KeyId", "KEYE2E1234");
        builder.UseSetting("Apns:PrivateKeyPem", apnsKey.ExportPkcs8PrivateKeyPem());
        builder.UseSetting("Apns:BundleId", "fr.atlas.app");
        builder.UseSetting("Wns:PackageSid", "ms-app://s-1-15-2-e2e");
        builder.UseSetting("Wns:ClientSecret", WnsClientSecret);
    }

    private static bool IsTokenEndpoint(Uri uri) => uri.IdnHost is "oauth2.googleapis.com" or "login.live.com";

    private static string NewApnsToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    /// <summary>
    /// Ligne écrite avant la validation des tokens (aucune migration ne la corrige) : l'entité est créée valide puis son
    /// token forcé, comme le fait la réhydratation EF Core d'une ligne existante.
    /// </summary>
    private static async Task<Guid> InsertLegacyDeviceAsync(
        WebApplicationFactory<Program> host, UserId userId, DevicePlatform platform, string token)
    {
        string validToken = platform == DevicePlatform.WindowsWns
            ? "https://placeholder.notify.windows.com/?token=placeholder"
            : NewApnsToken();
        var device = DeviceRegistration.Register(userId, platform, validToken, "Héritée", DateTimeOffset.UtcNow);
        typeof(DeviceRegistration).GetProperty(nameof(DeviceRegistration.Token))!.SetValue(device, token);

        using IServiceScope scope = host.Services.CreateScope();
        AtlasDbContext context = scope.ServiceProvider.GetRequiredService<AtlasDbContext>();
        context.DeviceRegistrations.Add(device);
        await context.SaveChangesAsync();
        return device.Id.Value;
    }

    private static async Task<List<DeviceRegistration>> ListDeviceRowsAsync(WebApplicationFactory<Program> host, UserId userId)
    {
        using IServiceScope scope = host.Services.CreateScope();
        AtlasDbContext context = scope.ServiceProvider.GetRequiredService<AtlasDbContext>();
        return await context.DeviceRegistrations.AsNoTracking().Where(device => device.UserId == userId).ToListAsync();
    }

    private static async Task RegisterDeviceAsync(HttpClient client, string platform, string token)
    {
        HttpResponseMessage response = await client.PostAsJsonAsync("/devices", new { platform, token, label = platform });
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"l'appareil {platform} est valide");
    }

    private static async Task<JsonElement[]> ListDevicesAsync(HttpClient client)
    {
        HttpResponseMessage response = await client.GetAsync("/devices");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray()];
    }

    private async Task<HttpClient> RegisterAndLoginAsync(WebApplicationFactory<Program> host)
    {
        HttpClient client = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        string email = $"push-{Guid.NewGuid():N}@example.com";

        (await client.PostAsJsonAsync("/auth/register", new { email, password = Password }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        Guid userId = factory.Emails.LastUserId;
        string verificationToken = Uri.EscapeDataString(factory.Emails.LastVerificationToken!);
        (await client.GetAsync($"/auth/verify-email?userId={userId}&token={verificationToken}"))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        HttpResponseMessage login = await client.PostAsJsonAsync("/auth/login", new { email, password = Password });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        string accessToken = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    private sealed record OutboundRequest(HttpMethod Method, Uri Uri, string? Authorization);

    /// <summary>
    /// Remplace le gestionnaire primaire de chaque client HTTP de l'hôte, <b>après</b> la configuration propre au client
    /// (un filtre enveloppe les actions de configuration) : aucune requête de l'hôte n'atteint le réseau.
    /// </summary>
    private sealed class RelayAllOutboundToWireMock(Uri wireMock, ConcurrentQueue<OutboundRequest> outbound)
        : IHttpMessageHandlerBuilderFilter
    {
        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
        {
            next(builder);
            builder.PrimaryHandler = new RelayToWireMock(wireMock, outbound);
        };
    }

    /// <summary>
    /// Relaie vers WireMock (chemin préfixé par l'hôte d'origine) les requêtes destinées aux services push simulés ;
    /// toute autre destination est bloquée. Chaque requête est enregistrée telle que le pipeline l'a émise.
    /// </summary>
    private sealed class RelayToWireMock(Uri wireMock, ConcurrentQueue<OutboundRequest> outbound) : HttpMessageHandler
    {
        private static readonly HttpClient WireMockClient = new();

        private static readonly string[] SimulatedHosts =
            ["fcm.googleapis.com", "oauth2.googleapis.com", "api.push.apple.com", "login.live.com"];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri target = request.RequestUri!;
            string? authorization = request.Headers.TryGetValues("Authorization", out IEnumerable<string>? values)
                ? string.Join(",", values)
                : null;
            outbound.Enqueue(new OutboundRequest(request.Method, target, authorization));

            string host = target.IdnHost;
            if (!SimulatedHosts.Contains(host) && !host.EndsWith(".notify.windows.com", StringComparison.Ordinal))
            {
                throw new HttpRequestException("Test : destination hors des services push simulés, requête bloquée.");
            }

            using var relayed = new HttpRequestMessage(request.Method, new Uri(wireMock, "/" + host + target.PathAndQuery));
            foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
            {
                relayed.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            if (request.Content is not null)
            {
                relayed.Content = new ByteArrayContent(await request.Content.ReadAsByteArrayAsync(cancellationToken));
                foreach (KeyValuePair<string, IEnumerable<string>> header in request.Content.Headers)
                {
                    relayed.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            return await WireMockClient.SendAsync(relayed, cancellationToken);
        }
    }

    private sealed record CapturedLog(LogLevel Level, string Category, string Message, string? Exception)
    {
        public string Text => $"{Category} {Message} {Exception}";
    }

    /// <summary>Capture tout ce qui est journalisé (niveau Trace compris), portées et exceptions incluses.</summary>
    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<CapturedLog> _entries = new();

        public IReadOnlyList<CapturedLog> Entries => [.. _entries];

        public void Clear() => _entries.Clear();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _entries);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(string category, ConcurrentQueue<CapturedLog> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
            {
                entries.Enqueue(new CapturedLog(LogLevel.None, category, $"[portée] {state}", null));
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                entries.Enqueue(new CapturedLog(logLevel, category, formatter(state, exception), exception?.ToString()));
        }
    }
}
