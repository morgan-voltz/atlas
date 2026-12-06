using Atlas.Domain.Users;

namespace Atlas.Domain.Notifications;

public interface IDeviceRegistrationRepository
{
    Task<DeviceRegistration?> GetByIdAsync(DeviceRegistrationId id, CancellationToken ct = default);

    /// <summary>Recherche un device par son token (pour faire un upsert si le client renvoie le même token).</summary>
    Task<DeviceRegistration?> GetByTokenAsync(string token, CancellationToken ct = default);

    Task<IReadOnlyList<DeviceRegistration>> GetByUserAsync(UserId userId, CancellationToken ct = default);

    Task AddAsync(DeviceRegistration registration, CancellationToken ct = default);

    Task RemoveAsync(DeviceRegistration registration, CancellationToken ct = default);

    /// <summary>
    /// Supprime immédiatement, en une requête ensembliste, l'enregistrement de ce token détenu par un autre compte que
    /// <paramref name="userId"/> (transfert du token au compte connecté sur l'appareil). Ne rien supprimer n'est pas
    /// une erreur : l'enregistrement lu peut avoir disparu entre-temps (compte effacé, appareil retiré, token mort
    /// nettoyé, transfert concurrent).
    /// </summary>
    Task DeleteByTokenOfOtherUsersAsync(string token, UserId userId, CancellationToken ct = default);
}
