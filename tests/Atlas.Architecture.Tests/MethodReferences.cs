using System.Reflection;
using System.Reflection.Emit;

namespace Atlas.Architecture.Tests;

/// <summary>
/// Trouve, par lecture du corps IL, les méthodes qui référencent une méthode donnée : appel direct ou virtuel
/// (<c>call</c>, <c>callvirt</c>, <c>newobj</c>), délégué (<c>ldftn</c>, <c>ldvirtftn</c>) ou arbre d'expression
/// (<c>ldtoken</c>). Règle plus fine qu'une dépendance de type (NetArchTest) : un type peut légitimement dépendre d'un
/// port sans avoir le droit d'en appeler une méthode précise. Le décodage suit la table des codes d'opération du
/// runtime (<see cref="OpCodes"/>) : seuls les vrais opérandes « méthode » ou « jeton » sont résolus, aucun octet
/// d'opérande n'est pris pour une instruction.
/// </summary>
internal static class MethodReferences
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                          | BindingFlags.Static | BindingFlags.DeclaredOnly;

    // Codes d'opération indexés par valeur ; ceux sur deux octets (préfixe 0xFE) ont une valeur négative.
    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(field => (OpCode)field.GetValue(null)!)
        .DistinctBy(opCode => opCode.Value)
        .ToDictionary(opCode => opCode.Value);

    /// <summary>
    /// Méthodes et constructeurs des <paramref name="assemblies"/> dont le corps référence <paramref name="target"/>,
    /// y compris ceux des types générés par le compilateur (machine à états d'une méthode <c>async</c>, closures).
    /// </summary>
    public static IEnumerable<MethodBase> MethodsReferencing(MethodInfo target, params Assembly[] assemblies) =>
        assemblies
            .SelectMany(assembly => assembly.GetTypes())
            .SelectMany(type => type.GetMethods(Declared).Cast<MethodBase>().Concat(type.GetConstructors(Declared)))
            .Where(method => References(method, target));

    private static bool References(MethodBase method, MethodInfo target)
    {
        byte[]? il = method.GetMethodBody()?.GetILAsByteArray();
        if (il is null)
        {
            return false;
        }

        Type[]? typeArguments = method.DeclaringType is { IsGenericType: true } declaringType
            ? declaringType.GetGenericArguments()
            : null;
        Type[]? methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;

        int offset = 0;
        while (offset < il.Length)
        {
            short value = il[offset] == 0xFE ? unchecked((short)(0xFE00 | il[offset + 1])) : il[offset];
            OpCode opCode = OpCodesByValue[value];
            offset += opCode.Size;

            if (opCode.OperandType is OperandType.InlineMethod or OperandType.InlineTok
                && method.Module.ResolveMember(BitConverter.ToInt32(il, offset), typeArguments, methodArguments)
                    is MethodBase referenced
                && referenced.Module == target.Module
                && referenced.MetadataToken == target.MetadataToken)
            {
                return true;
            }

            offset += OperandSize(opCode.OperandType, il, offset);
        }

        return false;
    }

    private static int OperandSize(OperandType operandType, byte[] il, int offset) => operandType switch
    {
        OperandType.InlineNone => 0,
        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
        OperandType.InlineVar => 2,
        OperandType.InlineI8 or OperandType.InlineR => 8,
        OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(il, offset)),
        _ => 4,
    };
}
