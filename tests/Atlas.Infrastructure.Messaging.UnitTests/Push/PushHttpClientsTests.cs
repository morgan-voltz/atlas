using System.Collections.Concurrent;
using System.Net;
using Atlas.Domain.Common;
using Atlas.Domain.Notifications;
using Atlas.Domain.Users;
using Atlas.Infrastructure.Messaging.Push;
using Atlas.Infrastructure.Messaging.Push.Apns;
using Atlas.Infrastructure.Messaging.Push.Fcm;
using Atlas.Infrastructure.Messaging.Push.Wns;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Atlas.Infrastructure.Messaging.UnitTests.Push;

/// <summary>
/// Câblage des clients HTTP du push (F-020, <c>docs/17</c> §14), sur le conteneur DI réel
/// (<see cref="DependencyInjection.AddMessagingInfrastructure"/>) avec les trois plateformes configurées : un client par
/// usage, durci (aucune redirection, pas de cookies, journalisation HTTP sans URL) et restreint aux destinations de sa
/// plateforme. Aucune requête ne quitte le processus : quand un test envoie, un filtre remplace le gestionnaire
/// primaire de chaque client — après sa propre configuration — par un enregistreur.
/// </summary>
public sealed class PushHttpClientsTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private static readonly NotificationPayload Payload =
        new("Titre", "Corps", new Dictionary<string, string> { ["type"] = "favorite-change" });

    private static readonly string[] AllPushClients =
    [
        PushHttpClients.Fcm, PushHttpClients.FcmToken, PushHttpClients.Apns, PushHttpClients.Wns,
        PushHttpClients.WnsToken,
    ];

    private const string FcmProjectId = "atlas-unit";
    private const string FcmAccessToken = "fcm-access-token-unit";
    private const string ApnsProviderToken = "apns-provider-jwt-unit";
    private const string WnsAccessToken = "wns-access-token-unit";
    private const string FcmDeviceToken = "fcm-device-token-unit";
    private const string ApnsDeviceToken = "1a2b3c4d5e6f708192a3b4c5d6e7f8091a2b3c4d5e6f708192a3b4c5d6e7f809";
    private const string WnsChannelSecret = "AwYAAAB-unit-channel-secret";
    private const string WnsChannelUri = $"https://db5p.notify.windows.com/?token={WnsChannelSecret}";
    private const string UnansweredFcmDeviceToken = "fcm-device-token-never-answered";

    private readonly IDeviceRegistrationRepository _devices = Substitute.For<IDeviceRegistrationRepository>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly CapturingLoggerProvider _logs = new();
    private readonly ConcurrentQueue<SentRequest> _sent = new();

    // Identifiants de service push simulés (les fournisseurs réels ont leurs propres tests).
    private readonly IFcmAccessTokenProvider _fcmTokens = Substitute.For<IFcmAccessTokenProvider>();
    private readonly IApnsAccessTokenProvider _apnsTokens = Substitute.For<IApnsAccessTokenProvider>();
    private readonly IWnsAccessTokenProvider _wnsTokens = Substitute.For<IWnsAccessTokenProvider>();

    public PushHttpClientsTests()
    {
        _fcmTokens.GetAccessTokenAsync(Arg.Any<CancellationToken>()).Returns(FcmAccessToken);
        _apnsTokens.GetTokenAsync(Arg.Any<CancellationToken>()).Returns(ApnsProviderToken);
        _wnsTokens.GetAccessTokenAsync(Arg.Any<CancellationToken>()).Returns(WnsAccessToken);
    }

    public void Dispose() => _logs.Dispose();

    [Fact]
    public async Task Each_platform_is_sent_to_its_own_service_with_its_own_credential_and_no_url_is_logged()
    {
        // Avant correctif : les trois dispatchers partageaient le client nommé « IPlatformPushDispatcher » ; l'adresse
        // de base APNs, posée en dernier, envoyait la requête FCM (et le jeton OAuth Google) à api.push.apple.com.
        UserId userId = UserId.New();
        _devices.GetByUserAsync(userId, Arg.Any<CancellationToken>()).Returns(new List<DeviceRegistration>
        {
            DeviceRegistration.Register(userId, DevicePlatform.FcmAndroid, FcmDeviceToken, null, Now),
            DeviceRegistration.Register(userId, DevicePlatform.ApnsIos, ApnsDeviceToken, null, Now),
            DeviceRegistration.Register(userId, DevicePlatform.WindowsWns, WnsChannelUri, null, Now),
        });
        await using ServiceProvider provider = BuildProvider(recordInsteadOfSending: true);

        using (IServiceScope scope = provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<INotificationDispatcher>()
                .DispatchAsync(userId, Payload, CancellationToken.None);
        }

        _sent.Select(request => $"{request.Uri.AbsoluteUri} | {request.Authorization}").Should().BeEquivalentTo(
            new[]
            {
                $"https://fcm.googleapis.com/v1/projects/{FcmProjectId}/messages:send | Bearer {FcmAccessToken}",
                $"https://api.push.apple.com/3/device/{ApnsDeviceToken} | bearer {ApnsProviderToken}",
                $"{WnsChannelUri} | Bearer {WnsAccessToken}",
            });

        // Journalisation HTTP du push : l'hôte et le statut, jamais le chemin ni la requête de l'URL — ni les journaux
        // par défaut d'IHttpClientFactory (catégories System.Net.Http.HttpClient.*), qui écrivent l'URI complète.
        IReadOnlyList<string> logs = _logs.Messages;
        logs.Should().Contain(message => message.Contains("Push APNs : POST api.push.apple.com → 200", StringComparison.Ordinal));
        logs.Should().Contain(message => message.Contains("Push WNS : POST db5p.notify.windows.com → 200", StringComparison.Ordinal));
        _logs.Categories.Should().NotContain(category => category.StartsWith("System.Net.Http.HttpClient", StringComparison.Ordinal));
        foreach (string secret in new[]
                 {
                     ApnsDeviceToken, WnsChannelSecret, WnsChannelUri, FcmDeviceToken, FcmAccessToken,
                     ApnsProviderToken, WnsAccessToken,
                 })
        {
            logs.Should().NotContain(message => message.Contains(secret, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_send_that_times_out_deprives_neither_the_next_devices_nor_the_next_platforms()
    {
        // docs/17 §14 (P8), câblage réel : délai du client FCM ramené à 1 s, service FCM qui accepte la requête du premier
        // appareil sans jamais répondre. HttpClient lève alors une TaskCanceledException alors que l'appelant n'a rien
        // annulé ; avant correctif, elle traversait le catch par appareil puis le composite : ni le second appareil FCM,
        // ni APNs, ni WNS n'étaient servis, et l'exception remontait jusqu'au job (comptes suivants non traités).
        UserId userId = UserId.New();
        _devices.GetByUserAsync(userId, Arg.Any<CancellationToken>()).Returns(new List<DeviceRegistration>
        {
            DeviceRegistration.Register(userId, DevicePlatform.FcmAndroid, UnansweredFcmDeviceToken, null, Now),
            DeviceRegistration.Register(userId, DevicePlatform.FcmAndroid, FcmDeviceToken, null, Now),
            DeviceRegistration.Register(userId, DevicePlatform.ApnsIos, ApnsDeviceToken, null, Now),
            DeviceRegistration.Register(userId, DevicePlatform.WindowsWns, WnsChannelUri, null, Now),
        });
        await using ServiceProvider provider = BuildProvider(
            recordInsteadOfSending: true,
            unansweredBodyMarker: UnansweredFcmDeviceToken,
            fcmTimeoutSeconds: 1);

        using (IServiceScope scope = provider.CreateScope())
        {
            Func<Task> dispatch = () => scope.ServiceProvider.GetRequiredService<INotificationDispatcher>()
                .DispatchAsync(userId, Payload, CancellationToken.None);

            await dispatch.Should().NotThrowAsync();
        }

        _sent.Select(request => request.Uri.IdnHost).Should().Equal(
            "fcm.googleapis.com", "fcm.googleapis.com", "api.push.apple.com", "db5p.notify.windows.com");
        _logs.Messages.Should().ContainSingle(message => message.StartsWith("FCM : exception réseau", StringComparison.Ordinal))
            .Which.Should().Contain("HttpClient.Timeout of 1 seconds elapsing");
        _logs.Messages.Should().NotContain(message => message.Contains(UnansweredFcmDeviceToken, StringComparison.Ordinal));
        await _devices.DidNotReceive().RemoveAsync(Arg.Any<DeviceRegistration>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_token_exchange_that_times_out_only_skips_its_own_platform()
    {
        // docs/17 §14 (P8) : l'échange de jeton se fait hors du catch par appareil ; un délai dépassé y fait échouer la
        // plateforme. Le composite la journalise et passe aux suivantes au lieu de laisser l'exception interrompre la
        // diffusion.
        UserId userId = UserId.New();
        _devices.GetByUserAsync(userId, Arg.Any<CancellationToken>()).Returns(new List<DeviceRegistration>
        {
            DeviceRegistration.Register(userId, DevicePlatform.FcmAndroid, FcmDeviceToken, null, Now),
            DeviceRegistration.Register(userId, DevicePlatform.ApnsIos, ApnsDeviceToken, null, Now),
            DeviceRegistration.Register(userId, DevicePlatform.WindowsWns, WnsChannelUri, null, Now),
        });
        _fcmTokens.GetAccessTokenAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromException<string>(
            new TaskCanceledException(
                "The request was canceled due to the configured HttpClient.Timeout of 30 seconds elapsing.",
                new TimeoutException("The operation was canceled."))));
        await using ServiceProvider provider = BuildProvider(recordInsteadOfSending: true);

        using (IServiceScope scope = provider.CreateScope())
        {
            Func<Task> dispatch = () => scope.ServiceProvider.GetRequiredService<INotificationDispatcher>()
                .DispatchAsync(userId, Payload, CancellationToken.None);

            await dispatch.Should().NotThrowAsync();
        }

        _sent.Select(request => request.Uri.IdnHost).Should().Equal("api.push.apple.com", "db5p.notify.windows.com");
        _logs.Messages.Should().ContainSingle(message =>
            message.StartsWith("Push : échec du dispatcher FcmNotificationDispatcher", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Every_push_client_follows_no_redirect_keeps_no_cookie_and_drops_the_default_http_loggers()
    {
        // Une requête redirigée garderait son corps (toast, assertion signée, secret client WNS) et ses en-têtes
        // spécifiques ; le chemin APNs et l'URL WNS portent des secrets d'appareil : pas de journaux HTTP par défaut.
        await using ServiceProvider provider = BuildProvider(recordInsteadOfSending: false);
        IHttpMessageHandlerFactory handlers = provider.GetRequiredService<IHttpMessageHandlerFactory>();

        foreach (string name in AllPushClients)
        {
            var chain = new List<string>();
            HttpMessageHandler handler = handlers.CreateHandler(name);
            while (handler is DelegatingHandler delegating)
            {
                chain.Add(delegating.GetType().Name);
                handler = delegating.InnerHandler!;
            }

            SocketsHttpHandler primary = handler.Should().BeOfType<SocketsHttpHandler>($"client {name}").Subject;
            primary.AllowAutoRedirect.Should().BeFalse($"le client {name} ne suit aucune redirection");
            primary.UseCookies.Should().BeFalse($"le client {name} ne garde aucun cookie");
            chain.Should().NotContain(
                new[] { "LoggingHttpMessageHandler", "LoggingScopeHttpMessageHandler" },
                $"le client {name} n'écrit pas l'URI de ses requêtes");
        }
    }

    [Theory]
    [InlineData(PushHttpClients.Fcm, "https://api.push.apple.com/v1/projects/atlas-unit/messages:send")]
    [InlineData(PushHttpClients.Fcm, "http://fcm.googleapis.com/v1/projects/atlas-unit/messages:send")]
    [InlineData(PushHttpClients.Fcm, "https://169.254.169.254/latest/meta-data/")]
    [InlineData(PushHttpClients.Apns, "https://fcm.googleapis.com/3/device/abcd")]
    [InlineData(PushHttpClients.Apns, "https://api.push.apple.com:2197/3/device/abcd")]
    [InlineData(PushHttpClients.Wns, "http://169.254.169.254/latest/meta-data/iam/security-credentials/")]
    [InlineData(PushHttpClients.Wns, "https://127.0.0.1/?token=AwYAAAB")]
    [InlineData(PushHttpClients.Wns, "https://attacker.example/?token=AwYAAAB")]
    [InlineData(PushHttpClients.Wns, "https://db5p.notify.windows.com.attacker.example/?token=AwYAAAB")]
    [InlineData(PushHttpClients.Wns, "https://db5p.notify.windows.com\uFF0Fattacker.example/?token=AwYAAAB")] // IdnHost lèverait
    [InlineData(PushHttpClients.Fcm, "https://fcm.googleapis.com\uFF0Fattacker.example/v1/projects/atlas-unit/messages:send")]
    [InlineData(PushHttpClients.Apns, "https://api.push.apple.com\u2025attacker.example/3/device/abcd")]
    public async Task A_send_client_refuses_any_destination_outside_its_service(string client, string destination)
    {
        // Dernier rempart au niveau HTTP : quel que soit le code appelant, aucun identifiant de service push ne part
        // vers un autre hôte que ceux de la plateforme — la requête n'atteint même pas le gestionnaire primaire.
        await using ServiceProvider provider = BuildProvider(recordInsteadOfSending: true);
        HttpClient http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(client);
        using var request = new HttpRequestMessage(HttpMethod.Post, destination);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer server-credential");

        Func<Task> send = () => http.SendAsync(request);

        await send.Should().ThrowAsync<HttpRequestException>();
        _sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData(PushHttpClients.Fcm, "https://fcm.googleapis.com/v1/projects/atlas-unit/messages:send")]
    [InlineData(PushHttpClients.Apns, "https://api.push.apple.com/3/device/abcd")]
    [InlineData(PushHttpClients.Apns, "https://api.sandbox.push.apple.com/3/device/abcd")]
    [InlineData(PushHttpClients.Wns, "https://wns2-by3p.notify.windows.com/w/?token=AwYAAAB")]
    public async Task A_send_client_reaches_the_destinations_of_its_service(string client, string destination)
    {
        await using ServiceProvider provider = BuildProvider(recordInsteadOfSending: true);
        HttpClient http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(client);

        using HttpResponseMessage response = await http.PostAsync(destination, content: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _sent.Should().ContainSingle().Which.Uri.AbsoluteUri.Should().Be(destination);
    }

    [Theory]
    [InlineData("https://fcm.googleapis.com/v1/projects/p/messages:send", true, false, false)]
    [InlineData("https://FCM.googleapis.com:443/x", true, false, false)]
    [InlineData("https://api.push.apple.com/3/device/ab", false, true, false)]
    [InlineData("https://api.sandbox.push.apple.com/3/device/ab", false, true, false)]
    [InlineData("https://db5p.notify.windows.com/?token=x", false, false, true)]
    [InlineData("http://fcm.googleapis.com/x", false, false, false)]
    [InlineData("https://fcm.googleapis.com:8443/x", false, false, false)]
    [InlineData("https://user@fcm.googleapis.com/x", false, false, false)]
    [InlineData("https://fcm.googleapis.com.attacker.example/x", false, false, false)]
    [InlineData("https://api.push.apple.com:2197/3/device/ab", false, false, false)]
    [InlineData("https://169.254.169.254/", false, false, false)]
    // Hôtes Unicode : refusés sans conversion IDNA (Uri.IdnHost lève sur les deux premiers ; les deux derniers se
    // normaliseraient en un hôte du service, mais aucun service push n'émet ni n'attend d'hôte Unicode).
    [InlineData("https://fcm.googleapis.com\uFF0Fattacker.example/x", false, false, false)]
    [InlineData("https://a\u200Db.notify.windows.com/?token=x", false, false, false)]
    [InlineData("https://\uFF46\uFF43\uFF4D.googleapis.com/x", false, false, false)]
    [InlineData("https://api\uFF0Epush.apple.com/3/device/ab", false, false, false)]
    public void Push_endpoints_are_https_hosts_of_each_service(string destination, bool fcm, bool apns, bool wns)
    {
        var uri = new Uri(destination);

        PushEndpoints.IsFcm(uri).Should().Be(fcm);
        PushEndpoints.IsApns(uri).Should().Be(apns);
        PushEndpoints.IsWns(uri).Should().Be(wns);
    }

    [Fact]
    public void The_push_http_logger_writes_the_host_and_never_the_path_or_the_query()
    {
        var capture = new CapturingLoggerProvider();
        using ILoggerFactory factory = LoggerFactory.Create(logging => logging.AddProvider(capture));
        var logger = new PushHttpClientLogger(factory.CreateLogger<PushHttpClientLogger>(), "APNs");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.push.apple.com/3/device/{ApnsDeviceToken}");
        using var response = new HttpResponseMessage(HttpStatusCode.Gone);

        logger.LogRequestStop(null, request, response, TimeSpan.FromMilliseconds(12));
        logger.LogRequestFailed(
            null, request, null, new HttpRequestException($"échec vers {request.RequestUri}"), TimeSpan.FromSeconds(30));

        capture.Messages.Should().HaveCount(2);
        capture.Messages.Should().OnlyContain(message => message.Contains("api.push.apple.com", StringComparison.Ordinal)
            && !message.Contains(ApnsDeviceToken, StringComparison.Ordinal)
            && !message.Contains("/3/device", StringComparison.Ordinal));
        capture.Messages[0].Should().Contain("410");
        capture.Messages[1].Should().Contain(nameof(HttpRequestException));
    }

    /// <param name="recordInsteadOfSending">Remplace le gestionnaire primaire de chaque client par un enregistreur.</param>
    /// <param name="unansweredBodyMarker">
    /// Requête dont le corps contient ce texte : acceptée par le service simulé, jamais répondue (seul le délai du
    /// client y met fin).
    /// </param>
    /// <param name="fcmTimeoutSeconds">Délai des clients FCM (<c>Fcm:TimeoutSeconds</c>), 30 s par défaut.</param>
    private ServiceProvider BuildProvider(
        bool recordInsteadOfSending,
        string? unansweredBodyMarker = null,
        int? fcmTimeoutSeconds = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Fcm:ProjectId"] = FcmProjectId,
            ["Fcm:ServiceAccountJson"] = "{}",
            ["Apns:TeamId"] = "TEAMUNIT01",
            ["Apns:KeyId"] = "KEYUNIT001",
            ["Apns:PrivateKeyPem"] = "non utilisée : fournisseur de jeton simulé",
            ["Apns:BundleId"] = "fr.atlas.app",
            ["Wns:PackageSid"] = "ms-app://s-1-15-2-unit",
            ["Wns:ClientSecret"] = "non utilisé : fournisseur de jeton simulé",
        };
        if (fcmTimeoutSeconds is { } timeout)
        {
            settings["Fcm:TimeoutSeconds"] = timeout.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs));
        services.AddSingleton(_devices);
        services.AddSingleton(_unitOfWork);
        services.AddMessagingInfrastructure(configuration);
        services.AddSingleton(_fcmTokens);
        services.AddSingleton(_apnsTokens);
        services.AddSingleton(_wnsTokens);

        if (recordInsteadOfSending)
        {
            services.AddSingleton<IHttpMessageHandlerBuilderFilter>(
                new RecordingPrimaryHandlerFilter(_sent, unansweredBodyMarker));
        }

        return services.BuildServiceProvider();
    }

    private sealed record SentRequest(Uri Uri, string? Authorization);

    /// <summary>
    /// Remplace le gestionnaire primaire de chaque client, après la configuration propre au client (le filtre enveloppe
    /// ses actions) : rien ne part sur le réseau.
    /// </summary>
    private sealed class RecordingPrimaryHandlerFilter(ConcurrentQueue<SentRequest> sent, string? unansweredBodyMarker)
        : IHttpMessageHandlerBuilderFilter
    {
        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
        {
            next(builder);
            builder.PrimaryHandler = new RecordingHandler(sent, unansweredBodyMarker);
        };
    }

    private sealed class RecordingHandler(ConcurrentQueue<SentRequest> sent, string? unansweredBodyMarker)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string? authorization = request.Headers.TryGetValues("Authorization", out IEnumerable<string>? values)
                ? string.Join(",", values)
                : null;
            sent.Enqueue(new SentRequest(request.RequestUri!, authorization));

            if (unansweredBodyMarker is not null
                && request.Content is not null
                && (await request.Content.ReadAsStringAsync(cancellationToken))
                    .Contains(unansweredBodyMarker, StringComparison.Ordinal))
            {
                // Service qui accepte la requête sans jamais répondre : HttpClient annule ce jeton à l'expiration de
                // son Timeout, puis lève une TaskCanceledException (« HttpClient.Timeout of … seconds elapsing »).
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<(string Category, string Message)> _entries = new();

        public IReadOnlyList<string> Messages => [.. _entries.Select(entry => entry.Message)];

        public IReadOnlyList<string> Categories => [.. _entries.Select(entry => entry.Category).Distinct()];

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _entries);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(string category, ConcurrentQueue<(string, string)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
            {
                entries.Enqueue((category, $"[portée] {state}"));
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                entries.Enqueue((category, $"{formatter(state, exception)} {exception}"));
        }
    }
}
