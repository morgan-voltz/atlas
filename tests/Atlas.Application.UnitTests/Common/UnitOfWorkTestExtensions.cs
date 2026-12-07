using Atlas.Domain.Common;
using NSubstitute;

namespace Atlas.Application.UnitTests.Common;

/// <summary>
/// Aides de test pour les handlers qui enregistrent par <see cref="IUnitOfWork.TrySaveChangesAsync"/> : vérifier les
/// règles d'unicité qu'ils déclarent savoir traduire, et simuler une course « vérifier puis insérer » perdue
/// (<c>docs/17</c> §16).
/// </summary>
internal static class UnitOfWorkTestExtensions
{
    /// <summary>
    /// Fait perdre la course d'insertion au prochain enregistrement traduisible : il rend <paramref name="violated"/>,
    /// les suivants réussissent.
    /// </summary>
    public static void LosesNextInsertRaceOn(this IUnitOfWork unitOfWork, UniqueConstraint violated) =>
        unitOfWork.TrySaveChangesAsync(Arg.Any<IReadOnlyCollection<UniqueConstraint>>(), Arg.Any<CancellationToken>())
            .Returns(violated, (UniqueConstraint?)null);

    /// <summary>
    /// Exactement un enregistrement, par <see cref="IUnitOfWork.TrySaveChangesAsync"/>, en attendant exactement les
    /// règles <paramref name="expected"/> ; aucun par <see cref="IUnitOfWork.SaveChangesAsync"/>.
    /// </summary>
    public static async Task ShouldHaveSavedOnceExpectingAsync(
        this IUnitOfWork unitOfWork,
        params UniqueConstraint[] expected)
    {
        await unitOfWork.Received(1).TrySaveChangesAsync(
            Arg.Is<IReadOnlyCollection<UniqueConstraint>>(actual =>
                actual.Count == expected.Length && expected.All(actual.Contains)),
            Arg.Any<CancellationToken>());
        await unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>Aucun enregistrement, par l'une ou l'autre voie.</summary>
    public static async Task ShouldNotHaveSavedAsync(this IUnitOfWork unitOfWork)
    {
        await unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
        await unitOfWork.DidNotReceive().TrySaveChangesAsync(
            Arg.Any<IReadOnlyCollection<UniqueConstraint>>(), Arg.Any<CancellationToken>());
    }
}
