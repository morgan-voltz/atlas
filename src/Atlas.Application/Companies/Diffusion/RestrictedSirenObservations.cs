using System.Collections.Concurrent;
using Atlas.Domain.Companies;

namespace Atlas.Application.Companies.Diffusion;

/// <summary>
/// <b>SIREN observés restreints</b> (glossaire §12.14, doc 04 §12.5.4) : SIREN dont le lecteur unique a produit une
/// fiche en diffusion restreinte pendant le traitement en cours (requête HTTP, job). Une instance par portée DI ; sûre
/// en concurrence (le job nocturne lit les fiches en parallèle). Vidée à la fin de la requête MediatR la plus externe
/// par <see cref="Common.Behaviors.StoredIdentityWithholdingBehavior{TRequest, TResponse}"/>, qui applique ces
/// observations aux données conservées de <b>tous</b> les suiveurs.
/// </summary>
internal sealed class RestrictedSirenObservations
{
    private readonly ConcurrentDictionary<Siren, byte> _sirens = new();
    private int _depth;

    /// <summary>Note qu'une fiche de <paramref name="siren"/> vient d'être évaluée restreinte.</summary>
    public void Observe(Siren siren) => _sirens.TryAdd(siren, 0);

    /// <summary>Entrée dans une requête MediatR (requêtes imbriquées comprises).</summary>
    public void Enter() => Interlocked.Increment(ref _depth);

    /// <summary>Sortie d'une requête MediatR : <c>true</c> si c'était la plus externe de la portée.</summary>
    public bool Exit() => Interlocked.Decrement(ref _depth) == 0;

    /// <summary>Retire et renvoie les SIREN observés depuis le dernier appel.</summary>
    public IReadOnlyList<Siren> Drain()
    {
        var drained = new List<Siren>(_sirens.Count);
        foreach (Siren siren in _sirens.Keys)
        {
            if (_sirens.TryRemove(siren, out _))
            {
                drained.Add(siren);
            }
        }

        return drained;
    }
}
