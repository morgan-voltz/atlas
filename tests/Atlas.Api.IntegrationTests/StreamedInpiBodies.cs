using WireMock.ResponseBuilders;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Réponses WireMock dont le corps arrive en plusieurs fois (<c>chunked</c>, sans <c>Content-Length</c>), chaque segment
/// après son délai, derrière des en-têtes immédiats : INPI qui cale après ses en-têtes ou dépasse un plafond en cours
/// de route. ⚠️ Une telle réponse ne sert qu'une requête.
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

    public static (TimeSpan Delay, string Text) Now(string text) => (TimeSpan.Zero, text);

    /// <summary>Silence de <paramref name="delay"/> puis fin du corps.</summary>
    public static (TimeSpan Delay, string Text) Silence(TimeSpan delay) => (delay, string.Empty);
}
