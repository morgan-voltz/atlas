using WireMock.ResponseBuilders;

namespace Atlas.Infrastructure.Inpi.IntegrationTests;

/// <summary>
/// Réponses WireMock dont le corps arrive en plusieurs fois (<c>Transfer-Encoding: chunked</c>, sans
/// <c>Content-Length</c>) : chaque segment est envoyé après son délai, juste après des en-têtes immédiats. Simule un
/// INPI qui cale après ses en-têtes, égrène son corps ou dépasse un plafond en cours de route. ⚠️ Une telle réponse ne
/// sert qu'une requête (file de segments propre au mapping).
/// </summary>
internal static class StreamedInpiBodies
{
    public static IResponseBuilder Create(string contentType, params (TimeSpan Delay, string Text)[] segments) =>
        Response.Create()
            .WithStatusCode(200)
            .WithHeader("Content-Type", contentType)
            .WithSseBody(async (_, queue) =>
            {
                foreach ((TimeSpan delay, string text) in segments)
                {
                    if (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay);
                    }

                    queue.Write(text);
                }

                queue.Close();
            });

    /// <summary>Segment immédiat.</summary>
    public static (TimeSpan Delay, string Text) Now(string text) => (TimeSpan.Zero, text);

    /// <summary>Segment envoyé après <paramref name="delay"/>.</summary>
    public static (TimeSpan Delay, string Text) After(TimeSpan delay, string text) => (delay, text);

    /// <summary>Silence de <paramref name="delay"/> puis fin du corps : bien plus long que les délais des tests.</summary>
    public static (TimeSpan Delay, string Text) Silence(TimeSpan delay) => (delay, string.Empty);
}
