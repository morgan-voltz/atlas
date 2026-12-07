using System.Diagnostics;
using System.Text;
using Atlas.Domain.Inpi;
using Atlas.Domain.IntellectualProperty;
using Atlas.Infrastructure.Inpi.Common;
using Atlas.Infrastructure.Inpi.Pi;
using Atlas.Shared.Result;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using static Atlas.Infrastructure.Inpi.IntegrationTests.StreamedInpiBodies;

namespace Atlas.Infrastructure.Inpi.IntegrationTests;

/// <summary>
/// docs/17 §17 côté INPI PI, contre WireMock : l'image de marque n'est servie que si l'INPI annonce et envoie une image
/// d'un format accepté (le <c>Content-Type</c> INPI était relayé sans contrôle — une page HTML de WAF aurait été servie
/// en <c>text/html</c>) ; corps JSON et images lus sous plafond et délai ; un rejet du pipeline de résilience (délai,
/// circuit ouvert) donne <c>inpi.unavailable</c>, et non plus une exception (HTTP 500).
/// </summary>
public sealed class InpiPiBoundedReadsIntegrationTests : IDisposable
{
    private const string DepositNumber = "4001234";
    private const string ImagePath = "/services/apidiffusion/api/marques/image/" + DepositNumber;
    private const string ImageOperation = "GET services/apidiffusion/api/marques/image/{numeroDepot}";
    private const string SearchPath = "/services/apidiffusion/api/marques/search";
    private const string NoticePath = "/services/apidiffusion/api/marques/notice/" + DepositNumber;
    private const string WafPage = "<html><body>The requested URL was rejected. Support ID: 1234</body></html>";

    private static readonly InpiAccessCredentials Credentials = new("user@inpi.fr", "secret");

    /// <summary>Silence de l'INPI simulé, bien au-delà du délai des tests (1 s).</summary>
    private static readonly TimeSpan LongSilence = TimeSpan.FromSeconds(4);

    /// <summary>Issue attendue d'un délai de 1 s : bien avant la fin du silence simulé.</summary>
    private static readonly TimeSpan WellBeforeTheSilenceEnds = TimeSpan.FromSeconds(3);

    private readonly WireMockServer _server = WireMockServer.Start();

    private readonly CapturingLogger<InpiPiTrademarkProvider> _log = new();

    public void Dispose() => _server.Stop();

    // ── Image de marque : formats acceptés, servis sous le type de leur signature ──────────────────────────────

    [Theory]
    [InlineData("image/jpeg", "jpeg", "image/jpeg")]
    [InlineData("image/jpg", "jpeg", "image/jpeg")]
    [InlineData("image/png", "png", "image/png")]
    [InlineData("image/gif", "gif", "image/gif")]
    [InlineData("image/webp", "webp", "image/webp")]
    [InlineData("image/bmp", "bmp", "image/bmp")]
    [InlineData("image/tiff", "tiff", "image/tiff")]
    [InlineData("IMAGE/PNG; charset=binary", "png", "image/png")]
    [InlineData("image/png", "jpeg", "image/jpeg")] // type mal annoncé : c'est la signature qui fait foi
    public async Task An_image_of_an_accepted_format_is_served_under_the_type_of_its_signature(
        string announcedType,
        string format,
        string servedType)
    {
        byte[] image = Images.Of(format);
        StubLogin();
        _server.Given(Request.Create().WithPath(ImagePath).UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", announcedType).WithBody(image));

        Result<TrademarkImage> result = await CreateProvider()
            .GetTrademarkImageAsync(new DepositNumber(DepositNumber), Credentials, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.ContentType.Should().Be(servedType);
        result.Value.Content.Should().Equal(image);
        _log.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData("text/html; charset=utf-8", "waf")] // page d'erreur d'un WAF servie en 200
    [InlineData("image/png", "waf")] // HTML sous un type d'image
    [InlineData("image/svg+xml", "svg")] // XML pouvant porter du script : jamais relayé
    [InlineData("application/json", "json")]
    [InlineData("application/octet-stream", "png")] // type non annoncé comme image
    [InlineData(null, "png")]
    [InlineData("image/png", "empty")]
    [InlineData("image/gif", "truncated-gif")]
    [InlineData("image/bmp", "fake-bmp")] // « BM » sans en-tête DIB : du texte, pas un BMP
    public async Task A_response_that_is_not_an_accepted_image_returns_unavailable_and_is_logged_without_content(
        string? announcedType,
        string body)
    {
        StubLogin();
        IResponseBuilder response = Response.Create().WithStatusCode(200).WithBody(Images.Refused(body));
        _server.Given(Request.Create().WithPath(ImagePath).UsingGet())
            .RespondWith(announcedType is null ? response : response.WithHeader("Content-Type", announcedType));

        Result<TrademarkImage> result = await CreateProvider()
            .GetTrademarkImageAsync(new DepositNumber(DepositNumber), Credentials, CancellationToken.None);

        result.Error!.Code.Should().Be("inpi.unavailable");
        CapturedLogEntry warning = _log.Warnings.Should().ContainSingle().Subject;
        warning.Properties["Operation"].Should().Be(ImageOperation);
        warning.Message.Should().Contain("hors contrat");
        warning.AllText.Should().NotContain(DepositNumber).And.NotContain("rejected").And.NotContain("alert");
    }

    [Fact]
    public async Task No_content_means_the_trademark_has_no_image()
    {
        // 204 : pas une image vide servie en 200, ni une panne — l'absence d'image (404 trademarks.image_not_found).
        StubLogin();
        _server.Given(Request.Create().WithPath(ImagePath).UsingGet()).RespondWith(Response.Create().WithStatusCode(204));

        Result<TrademarkImage> result = await CreateProvider()
            .GetTrademarkImageAsync(new DepositNumber(DepositNumber), Credentials, CancellationToken.None);

        result.Error!.Code.Should().Be("trademarks.image_not_found");
    }

    [Fact]
    public async Task The_image_request_asks_for_the_accepted_image_formats_only()
    {
        StubLogin();
        _server.Given(Request.Create().WithPath(ImagePath).UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "image/png")
                .WithBody(Images.Of("png")));

        await CreateProvider().GetTrademarkImageAsync(new DepositNumber(DepositNumber), Credentials, CancellationToken.None);

        WireMock.IRequestMessage request = _server.LogEntries.Single(entry => entry.RequestMessage!.Path == ImagePath)
            .RequestMessage!;
        request.Headers!["Accept"].Should().ContainSingle()
            .Which.Should().Be("image/jpeg, image/png, image/gif, image/webp, image/bmp, image/tiff");
    }

    [Fact]
    public async Task An_image_beyond_its_ceiling_returns_unavailable()
    {
        StubLogin();
        byte[] large = [.. Images.Of("png"), .. new byte[20_000]];
        _server.Given(Request.Create().WithPath(ImagePath).UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "image/png").WithBody(large));

        Result<TrademarkImage> result = await CreateProvider(new InpiOptions { MaxImageBytes = 8_192 })
            .GetTrademarkImageAsync(new DepositNumber(DepositNumber), Credentials, CancellationToken.None);

        result.Error!.Code.Should().Be("inpi.unavailable");
        CapturedLogEntry warning = _log.Warnings.Should().ContainSingle().Subject;
        warning.Properties["Operation"].Should().Be(ImageOperation);
        warning.Properties["MaxBytes"].Should().Be(8_192L);
    }

    // ── Corps JSON PI ──────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_search_whose_body_falls_silent_returns_unavailable()
    {
        StubLogin();
        _server.Given(Request.Create().WithPath(SearchPath).UsingPost())
            .RespondWith(Create("application/json", Now("""{"results":[{"marque":"NI"""), Silence(TimeSpan.FromSeconds(4))));

        var elapsed = Stopwatch.StartNew();
        Result<PagedResult<TrademarkSummary>> result = await CreateProvider(new InpiOptions { TimeoutSeconds = 1 })
            .SearchTrademarksAsync(new TrademarkSearchQuery("nike", 1, 20), Credentials, CancellationToken.None);

        result.Error!.Code.Should().Be("inpi.unavailable");
        elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        CapturedLogEntry warning = _log.Warnings.Should().ContainSingle().Subject;
        warning.Properties["Operation"].Should().Be("POST services/apidiffusion/api/marques/search");
        warning.AllText.Should().NotContain("nike");
    }

    [Fact]
    public async Task A_notice_beyond_the_json_ceiling_returns_unavailable()
    {
        StubLogin();
        _server.Given(Request.Create().WithPath(NoticePath).UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json")
                .WithBody("{\"marque\":\"NIKE\",\"padding\":\"" + new string('x', 5_000) + "\"}"));

        Result<TrademarkDetail> result = await CreateProvider(new InpiOptions { MaxJsonBodyBytes = 1_024 })
            .GetTrademarkAsync(new DepositNumber(DepositNumber), Credentials, CancellationToken.None);

        result.Error!.Code.Should().Be("inpi.unavailable");
        _log.Warnings.Should().ContainSingle().Which.Message.Should().Contain("au-delà du plafond");
    }

    // ── Corps jamais lus : primer CSRF et login (seuls leurs cookies comptent) ──────────────────────────────────

    [Fact]
    public async Task A_csrf_primer_whose_body_falls_silent_does_not_hold_up_the_session()
    {
        // Le primer n'est lu que pour son cookie XSRF-TOKEN. En ResponseContentRead, HttpClient attendait son corps
        // en entier, sans délai ni plafond, avant de rendre la main : ici 4 s de silence. (WireMock sert un corps en
        // flux toujours en 200, que le primer tolère comme son 403 habituel.)
        _server.Given(Request.Create().WithPath("/auth/login").UsingPost().WithHeader("X-CSRF-TOKEN", "Fetch"))
            .AtPriority(1)
            .RespondWith(Create("application/json", Now("""{"status":403,"error":"""), Silence(LongSilence))
                .WithHeader("Set-Cookie", "XSRF-TOKEN=xsrf-primer; Path=/"));
        _server.Given(Request.Create().WithPath("/auth/login").UsingPost())
            .AtPriority(2)
            .RespondWith(Response.Create().WithStatusCode(200)
                .WithHeader("Set-Cookie", "access_token=abc-token; Path=/; HttpOnly", "XSRF-TOKEN=xsrf-123; Path=/"));
        StubImage();

        var elapsed = Stopwatch.StartNew();
        Result<TrademarkImage> result = await CreateProvider(new InpiOptions { TimeoutSeconds = 1 })
            .GetTrademarkImageAsync(new DepositNumber(DepositNumber), Credentials, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        elapsed.Elapsed.Should().BeLessThan(WellBeforeTheSilenceEnds);
        LoginRequestsWith("X-XSRF-TOKEN", "xsrf-primer").Should().Be(1, "le cookie du primer a bien servi au login");
    }

    [Fact]
    public async Task A_login_whose_body_falls_silent_still_opens_the_session_from_its_cookies()
    {
        // Le login n'est lu que pour ses cookies (access_token, XSRF-TOKEN) : son corps ne doit pas être attendu.
        _server.Given(Request.Create().WithPath("/auth/login").UsingPost().WithHeader("X-CSRF-TOKEN", "Fetch"))
            .AtPriority(1)
            .RespondWith(Response.Create().WithStatusCode(403).WithHeader("Set-Cookie", "XSRF-TOKEN=xsrf-primer; Path=/"));
        _server.Given(Request.Create().WithPath("/auth/login").UsingPost())
            .AtPriority(2)
            .RespondWith(Create("application/json", Now("""{"user":{"login":"""), Silence(LongSilence))
                .WithHeader("Set-Cookie", "access_token=abc-token; Path=/; HttpOnly", "XSRF-TOKEN=xsrf-123; Path=/"));
        StubImage();

        var elapsed = Stopwatch.StartNew();
        Result<TrademarkImage> result = await CreateProvider(new InpiOptions { TimeoutSeconds = 1 })
            .GetTrademarkImageAsync(new DepositNumber(DepositNumber), Credentials, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        elapsed.Elapsed.Should().BeLessThan(WellBeforeTheSilenceEnds);
        WireMock.IRequestMessage image = _server.LogEntries.Single(entry => entry.RequestMessage!.Path == ImagePath)
            .RequestMessage!;
        image.Headers!["Cookie"].Should().ContainSingle().Which.Should().Contain("access_token=abc-token");
    }

    // ── Rejets du pipeline de résilience ──────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("timeout")]
    [InlineData("circuit-ouvert")]
    [InlineData("circuit-isolé")]
    [InlineData("limiteur")]
    public async Task A_resilience_rejection_of_a_diffusion_call_returns_unavailable_instead_of_throwing(string rejection)
    {
        // Seuls les appels de diffusion sont rejetés : l'authentification aboutit. Avant correctif, l'exception Polly
        // traversait l'adapter PI (HTTP 500 sur /trademarks et /patents).
        StubLogin();
        InpiPiTrademarkProvider provider = CreateProvider(
            handler: new SelectiveRejectingHandler(
                ResilienceRejections.Create(rejection),
                request => request.RequestUri!.AbsolutePath.Contains("/apidiffusion/", StringComparison.Ordinal)));
        var depositNumber = new DepositNumber(DepositNumber);
        PublicationNumber publicationNumber = PublicationNumber.Create("FR3000000A1").Value;

        Result<PagedResult<TrademarkSummary>> search =
            await provider.SearchTrademarksAsync(new TrademarkSearchQuery("nike", 1, 20), Credentials, default);
        Result<TrademarkDetail> notice = await provider.GetTrademarkAsync(depositNumber, Credentials, default);
        Result<TrademarkImage> image = await provider.GetTrademarkImageAsync(depositNumber, Credentials, default);
        Result<PagedResult<PatentSummary>> patents = await provider.SearchPatentsAsync(
            new PatentSearchQuery("batterie", null, null, 1, 20), Credentials, default);
        Result<PatentDetail> patent =
            await provider.GetPatentByPublicationNumberAsync(publicationNumber, Credentials, default);

        new Error[] { search.Error!, notice.Error!, image.Error!, patents.Error!, patent.Error! }
            .Should().OnlyContain(error => error.Code == "inpi.unavailable");
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("circuit-ouvert")]
    public async Task A_resilience_rejection_of_the_login_returns_unavailable_instead_of_throwing(string rejection)
    {
        // Primer CSRF et login passent par le même client PI : un rejet y donnait aussi une exception.
        var handler = new SelectiveRejectingHandler(ResilienceRejections.Create(rejection), _ => true);

        Result<PagedResult<TrademarkSummary>> result = await CreateProvider(handler: handler)
            .SearchTrademarksAsync(new TrademarkSearchQuery("nike", 1, 20), Credentials, CancellationToken.None);

        result.Error!.Code.Should().Be("inpi.unavailable");
        handler.Rejected.Should().Be(1, "le primer est rejeté : ni login ni recherche ensuite");
    }

    private InpiPiTrademarkProvider CreateProvider(InpiOptions? options = null, HttpMessageHandler? handler = null)
    {
        var httpClient = new HttpClient(handler ?? new HttpClientHandler { UseCookies = false })
        {
            BaseAddress = new Uri(_server.Url! + "/"),
        };
        return new InpiPiTrademarkProvider(
            httpClient, new MemoryCache(new MemoryCacheOptions()), Options.Create(options ?? new InpiOptions()), _log);
    }

    private void StubLogin() =>
        _server
            .Given(Request.Create().WithPath("/auth/login").UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Set-Cookie", "access_token=abc-token; Path=/; HttpOnly", "XSRF-TOKEN=xsrf-123; Path=/"));

    private void StubImage() =>
        _server.Given(Request.Create().WithPath(ImagePath).UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "image/png")
                .WithBody(Images.Of("png")));

    /// <summary>Logins (hors primer) reçus avec l'en-tête <paramref name="header"/> à <paramref name="value"/>.</summary>
    private int LoginRequestsWith(string header, string value) =>
        _server.LogEntries.Count(entry =>
            entry.RequestMessage!.Path == "/auth/login"
            && entry.RequestMessage.Headers!.TryGetValue(header, out WireMock.Types.WireMockList<string>? values)
            && values.Contains(value));

    /// <summary>Débuts de fichiers : signatures des formats acceptés, et corps qui n'en sont pas.</summary>
    private static class Images
    {
        public static byte[] Of(string format) => format switch
        {
            "jpeg" => [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, .. "JFIF"u8, 0x00, 0x01, 0x02],
            "png" => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, .. "IHDR"u8],
            "gif" => [.. "GIF89a"u8, 0x01, 0x00, 0x01, 0x00, 0x80, 0x00, 0x00],
            "webp" => [.. "RIFF"u8, 0x24, 0x00, 0x00, 0x00, .. "WEBPVP8 "u8],
            "bmp" => [.. "BM"u8, 0x3A, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x36, 0x00, 0x00, 0x00, 0x28, 0x00, 0x00, 0x00],
            "tiff" => [0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00],
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Format inconnu."),
        };

        public static byte[] Refused(string body) => body switch
        {
            "waf" => Encoding.UTF8.GetBytes(WafPage),
            "svg" => Encoding.UTF8.GetBytes(
                """<svg xmlns="http://www.w3.org/2000/svg"><script>alert(document.cookie)</script></svg>"""),
            "json" => Encoding.UTF8.GetBytes("""{"image":"iVBORw0KGgo="}"""),
            "png" => Of("png"),
            "empty" => [],
            "truncated-gif" => "GIF8"u8.ToArray(),
            "fake-bmp" => Encoding.ASCII.GetBytes("BM: marque refusée par le WAF, contactez le support"),
            _ => throw new ArgumentOutOfRangeException(nameof(body), body, "Corps inconnu."),
        };
    }

    /// <summary>
    /// Transport réel vers le WireMock, sauf pour les requêtes que <paramref name="reject"/> désigne : rejetées comme
    /// le ferait le pipeline de résilience (cf. <see cref="ResilienceRejections"/>).
    /// </summary>
    private sealed class SelectiveRejectingHandler(Exception rejection, Func<HttpRequestMessage, bool> reject)
        : DelegatingHandler(new HttpClientHandler { UseCookies = false })
    {
        public int Rejected { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (!reject(request))
            {
                return base.SendAsync(request, cancellationToken);
            }

            Rejected++;
            return Task.FromException<HttpResponseMessage>(rejection);
        }
    }
}
