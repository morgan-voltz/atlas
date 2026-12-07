namespace Atlas.Infrastructure.Inpi.Common;

/// <summary>
/// Lecture d'un corps de réponse INPI abandonnée par <see cref="InpiBodyStream"/> : plafond de taille dépassé, INPI
/// muet ou trop lent, transport coupé. Le flux l'a déjà journalisée (jamais le contenu). Dérive d'
/// <see cref="IOException"/>, comme toute coupure d'un flux : un consommateur générique — archive F-014, réponse HTTP
/// servie en flux — la traite comme telle.
/// </summary>
internal sealed class InpiBodyReadException : IOException
{
    public InpiBodyReadException()
        : this(InpiBodyReadFailure.Interrupted)
    {
    }

    public InpiBodyReadException(string message)
        : base(message)
    {
        Failure = InpiBodyReadFailure.Interrupted;
    }

    public InpiBodyReadException(string message, Exception innerException)
        : base(message, innerException)
    {
        Failure = InpiBodyReadFailure.Interrupted;
    }

    public InpiBodyReadException(InpiBodyReadFailure failure, Exception? innerException = null)
        : base(MessageFor(failure), innerException)
    {
        Failure = failure;
    }

    /// <summary>Borne atteinte ou coupure constatée.</summary>
    public InpiBodyReadFailure Failure { get; }

    private static string MessageFor(InpiBodyReadFailure failure) => failure switch
    {
        InpiBodyReadFailure.TooLarge => "Corps de réponse INPI abandonné : plafond de taille dépassé.",
        InpiBodyReadFailure.Stalled => "Corps de réponse INPI abandonné : aucun octet reçu dans le délai.",
        InpiBodyReadFailure.TooSlow => "Corps de réponse INPI abandonné : budget de lecture épuisé.",
        _ => "Corps de réponse INPI abandonné : transport interrompu.",
    };
}

/// <summary>Cause de l'abandon d'une lecture de corps INPI (<see cref="InpiBodyReadException"/>).</summary>
internal enum InpiBodyReadFailure
{
    /// <summary>Corps plus long que le plafond, annoncé (<c>Content-Length</c>) ou constaté en lisant.</summary>
    TooLarge,

    /// <summary>Aucun octet reçu pendant le délai d'inactivité.</summary>
    Stalled,

    /// <summary>Budget d'attente cumulée épuisé (INPI qui égrène le corps).</summary>
    TooSlow,

    /// <summary>Connexion coupée ou corps tronqué par le transport.</summary>
    Interrupted,
}
