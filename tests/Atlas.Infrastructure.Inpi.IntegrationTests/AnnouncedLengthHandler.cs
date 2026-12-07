using System.Net;
using System.Net.Http.Headers;

namespace Atlas.Infrastructure.Inpi.IntegrationTests;

/// <summary>
/// Transport de test qui répond à chaque requête par un corps dont la taille est annoncée (<c>Content-Length</c>).
/// WireMock.Net répond toujours en <c>chunked</c>, sans <c>Content-Length</c> : ce handler couvre le refus d'un corps
/// annoncé au-delà du plafond, avant toute lecture.
/// </summary>
internal sealed class AnnouncedLengthHandler(byte[] body, string contentType) : HttpMessageHandler
{
    public int Calls { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        Calls++;
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        content.Headers.ContentLength = body.Length;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
    }
}
