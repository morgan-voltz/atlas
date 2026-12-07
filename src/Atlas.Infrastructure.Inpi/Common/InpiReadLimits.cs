namespace Atlas.Infrastructure.Inpi.Common;

/// <summary>
/// Bornes de lecture d'un corps de réponse INPI, appliquées par <see cref="InpiBodyStream"/> une fois les en-têtes
/// reçus : le pipeline de résilience (ADR-007) ne couvre que l'attente des en-têtes, et <c>HttpClient</c> lirait sinon
/// le corps sans délai (<c>Timeout</c> infini) ni limite de taille (2 Gio).
/// </summary>
/// <param name="MaxBytes">
/// Taille maximale du corps, annoncée par <c>Content-Length</c> comme constatée en lisant.
/// </param>
/// <param name="InactivityTimeout">Attente maximale d'une lecture : un INPI muet aussi longtemps est abandonné.</param>
/// <param name="ReadBudget">
/// Temps total passé à attendre l'INPI pendant la lecture du corps. Le temps que met le consommateur entre deux
/// lectures (client HTTP qui télécharge une pièce en flux, écriture d'une archive) n'est pas compté.
/// </param>
internal readonly record struct InpiReadLimits(long MaxBytes, TimeSpan InactivityTimeout, TimeSpan ReadBudget);
