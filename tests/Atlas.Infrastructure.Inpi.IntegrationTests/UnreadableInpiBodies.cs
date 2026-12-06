namespace Atlas.Infrastructure.Inpi.IntegrationTests;

/// <summary>
/// Corps de réponse 200 illisibles que l'INPI — ou un WAF, une passerelle placés devant lui — peut servir. Chacun
/// faisait lever une exception au parsing (HTTP 500 côté API) là où il n'était pas capturé ; tous doivent donner
/// <c>inpi.unavailable</c> (502) et un <c>Warning</c> sans le contenu du corps.
/// </summary>
internal static class UnreadableInpiBodies
{
    /// <summary>Couples (type de contenu, corps).</summary>
    public static TheoryData<string, string> All => new()
    {
        // Corps vide.
        { "application/json", string.Empty },
        // Page d'erreur HTML d'un WAF servie en 200.
        { "text/html; charset=utf-8", "<html><body>The requested URL was rejected.</body></html>" },
        // JSON tronqué (connexion coupée, proxy).
        { "application/json", """{"siren":"552032534","formality":{"content":{"personneMorale":""" },
        // Jeu de caractères inconnu de .NET : System.Net.Http.Json ne peut pas décoder le corps.
        { "application/json; charset=x-inconnu", "{}" },
        // UTF-7, connu mais désactivé depuis .NET 5 : NotSupportedException et non InvalidOperationException.
        { "application/json; charset=utf-7", "{}" },
        { "application/json; charset=\"utf-7\"", "{}" },
    };
}
