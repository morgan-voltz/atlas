using Atlas.Application.Companies.Diffusion;
using Atlas.Application.Inpi;
using Atlas.Domain.Common;
using Atlas.Domain.Companies;
using Atlas.Domain.Favorites;
using Atlas.Domain.Inpi;
using Atlas.Domain.Security;
using Atlas.Domain.Users;
using Atlas.Shared.Result;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Atlas.Application.Favorites.AddCompanyFavorite;

/// <summary>
/// Ajout d'un favori (F-017). Le nom conservé est <b>relu côté serveur</b> (un appel INPI) et passé par la politique
/// de diffusion (doc 04 §12.5) : dénomination d'une entité diffusible, <c>null</c> sinon. Si la fiche ne peut pas être
/// lue (compte INPI absent ou illisible, INPI indisponible, SIREN inconnu), le favori est ajouté sans nom — le job
/// nocturne le complétera.
/// </summary>
internal sealed class AddCompanyFavoriteHandler(
    ICompanyFavoriteRepository favorites,
    IInpiCredentialsRepository inpiCredentials,
    ICryptoService crypto,
    DiffusableCompanyReader companyReader,
    IDateTimeProvider clock,
    IUnitOfWork unitOfWork,
    ILogger<AddCompanyFavoriteHandler> logger) : IRequestHandler<AddCompanyFavoriteCommand, Result>
{
    public async Task<Result> Handle(AddCompanyFavoriteCommand request, CancellationToken cancellationToken)
    {
        Result<Siren> parsed = Siren.Create(request.SirenValue);
        if (parsed.IsFailure)
        {
            return Result.Fail(CompanyFavoriteErrors.InvalidSiren(request.SirenValue));
        }

        Siren siren = parsed.Value;
        var userId = new UserId(request.UserId);

        CompanyFavorite? existing =
            await favorites.GetByUserAndSirenAsync(userId, siren, cancellationToken);
        if (existing is not null)
        {
            return Result.Fail(CompanyFavoriteErrors.AlreadyFavorite(siren.Value));
        }

        string? validatedName = await ReadValidatedNameAsync(request.UserId, siren, cancellationToken);

        var favorite = CompanyFavorite.Mark(userId, siren, validatedName, clock.UtcNow);
        await favorites.AddAsync(favorite, cancellationToken);

        // Course (double clic) : l'ajout simultané du même favori a passé le même contrôle → même réponse
        // (docs/17 §16).
        if (await unitOfWork.TrySaveChangesAsync([UniqueConstraint.CompanyFavoriteUserSiren], cancellationToken)
            is not null)
        {
            return Result.Fail(CompanyFavoriteErrors.AlreadyFavorite(siren.Value));
        }

        return Result.Ok();
    }

    /// <summary>Dénomination conservable (entité diffusible) ou <c>null</c> (restreinte ou fiche illisible).</summary>
    private async Task<string?> ReadValidatedNameAsync(Guid userId, Siren siren, CancellationToken cancellationToken)
    {
        Result<InpiAccessCredentials> access =
            await InpiAccessResolver.ResolveAsync(inpiCredentials, crypto, userId, cancellationToken);
        Error? failure = access.Error;
        if (access.IsSuccess)
        {
            Result<UniteLegaleDiffusable> company =
                await companyReader.GetAsync(siren, access.Value!, cancellationToken);
            if (company.IsSuccess)
            {
                UniteLegaleConservable conservable = company.Value!.Conservable;
                return conservable.IdentityWithheld ? null : conservable.Denomination;
            }

            failure = company.Error;
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Favoris : SIREN {Siren} ajouté sans nom validé ({Code}), complété au prochain rafraîchissement.",
                siren.Value,
                failure!.Code);
        }

        return null;
    }
}
