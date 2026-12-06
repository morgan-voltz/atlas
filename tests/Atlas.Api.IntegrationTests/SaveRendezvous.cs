using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Atlas.Api.IntegrationTests;

/// <summary>
/// Intercepteur d'enregistrement EF Core qui rend une course « vérifier puis insérer » <b>déterministe</b> : une fois
/// armé pour N participants, il retient chacun des N enregistrements suivants juste avant l'écriture en base, jusqu'à
/// ce que les N soient arrivés, puis les relâche ensemble. Chaque requête a donc fait son contrôle préalable (aucune
/// ligne encore) et préparé son insertion avant que la première n'écrive : l'index unique tranche à chaque exécution,
/// pas seulement quand l'ordonnancement s'y prête. Les écritures ont lieu pour de vrai, en parallèle, sur PostgreSQL.
/// </summary>
/// <remarks>
/// À un coup : passé le N-ième arrivant, les enregistrements suivants (nouvel essai d'un handler, requêtes de
/// vérification du test) ne sont plus retenus. Si un participant n'arrive jamais (requête refusée avant d'écrire), les
/// autres sont relâchés après <see cref="Timeout"/> et <see cref="AllArrived"/> reste faux : le test le signale plutôt
/// que de rester bloqué.
/// </remarks>
internal sealed class SaveRendezvous : SaveChangesInterceptor
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly Lock _lock = new();
    private TaskCompletionSource? _gate;
    private int _missing;

    /// <summary>Vrai quand les N participants du dernier armement se sont tous présentés avant d'écrire.</summary>
    public bool AllArrived { get; private set; }

    public void Arm(int participants)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(participants, 2);

        lock (_lock)
        {
            _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _missing = participants;
            AllArrived = false;
        }
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        TaskCompletionSource? gate = Join();
        if (gate is not null)
        {
            await Task.WhenAny(gate.Task, Task.Delay(Timeout, cancellationToken));
        }

        return result;
    }

    private TaskCompletionSource? Join()
    {
        lock (_lock)
        {
            if (_gate is null)
            {
                return null;
            }

            TaskCompletionSource gate = _gate;
            if (--_missing == 0)
            {
                _gate = null;
                AllArrived = true;
                gate.SetResult();
            }

            return gate;
        }
    }
}
