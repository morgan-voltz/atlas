using System.Reflection;
using System.Reflection.Emit;

namespace Atlas.Architecture.Tests;

/// <summary>
/// Trouve, par lecture du corps IL, les méthodes qui référencent une méthode donnée : appel direct ou virtuel
/// (<c>call</c>, <c>callvirt</c>, <c>newobj</c>), délégué (<c>ldftn</c>, <c>ldvirtftn</c>) ou arbre d'expression
/// (<c>ldtoken</c>). Règle plus fine qu'une dépendance de type (NetArchTest) : un type peut légitimement dépendre d'un
/// port sans avoir le droit d'en appeler une méthode précise. Le décodage suit la table des codes d'opération du
/// runtime (<see cref="OpCodes"/>) : seuls les vrais opérandes « méthode » ou « jeton » sont résolus, aucun octet
/// d'opérande n'est pris pour une instruction. Hors de portée, comme pour toute analyse statique : un appel par
/// réflexion ou par <c>dynamic</c>. Contre-épreuves permanentes : <see cref="MethodReferencesTests"/>.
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
    /// Les <paramref name="roots"/> et les assemblies Atlas qu'elles référencent, transitivement. Depuis la composition
    /// root (<c>Atlas.Api</c>) : tout le code exécuté par l'API — domaine, Application et chaque adapter
    /// <c>Atlas.Infrastructure.*</c>. Calculé à partir des références compilées et non listé : un adapter câblé plus
    /// tard dans l'API est couvert sans retoucher les règles qui s'en servent. Une assembly référencée par un
    /// <c>.csproj</c> mais dont aucun type n'est utilisé n'apparaît pas dans les références compilées : à passer en
    /// racine.
    /// </summary>
    public static IReadOnlyList<Assembly> AtlasAssembliesReachableFrom(params IEnumerable<Assembly> roots)
    {
        var reached = new Dictionary<string, Assembly>(StringComparer.Ordinal);
        var pending = new Stack<Assembly>(roots);
        while (pending.TryPop(out Assembly? assembly))
        {
            if (!reached.TryAdd(assembly.GetName().Name!, assembly))
            {
                continue;
            }

            foreach (AssemblyName reference in assembly.GetReferencedAssemblies())
            {
                if (reference.Name!.StartsWith("Atlas.", StringComparison.Ordinal) && !reached.ContainsKey(reference.Name))
                {
                    pending.Push(Assembly.Load(reference));
                }
            }
        }

        return [.. reached.Values.OrderBy(assembly => assembly.GetName().Name, StringComparer.Ordinal)];
    }

    /// <summary>
    /// <paramref name="portMethod"/> (méthode d'une interface) et ses implémentations dans les
    /// <paramref name="assemblies"/> : sans elles, un appel direct de la classe concrète — dans l'adapter qui
    /// implémente le port, seul à la voir — échapperait à une règle posée sur l'interface.
    /// </summary>
    public static IReadOnlyList<MethodInfo> WithImplementations(MethodInfo portMethod, IEnumerable<Assembly> assemblies)
    {
        Type port = portMethod.DeclaringType!;
        IEnumerable<MethodInfo> implementations = assemblies
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => !type.IsInterface && port.IsAssignableFrom(type))
            .Select(type => type.GetInterfaceMap(port))
            .Select(map => map.TargetMethods[Array.FindIndex(map.InterfaceMethods, method => SameMethod(method, portMethod))]);

        return [portMethod, .. implementations.Distinct()];
    }

    /// <summary>
    /// Méthodes et constructeurs des <paramref name="assemblies"/> dont le corps référence l'une des
    /// <paramref name="targets"/>, y compris ceux des types générés par le compilateur (machine à états d'une méthode
    /// <c>async</c>, closures).
    /// </summary>
    public static IEnumerable<MethodBase> MethodsReferencing(
        IReadOnlyCollection<MethodInfo> targets,
        IEnumerable<Assembly> assemblies)
    {
        HashSet<(Module Module, int Token)> targetKeys = [.. targets.Select(target => (target.Module, target.MetadataToken))];

        return assemblies
            .SelectMany(assembly => assembly.GetTypes())
            .SelectMany(type => type.GetMethods(Declared).Cast<MethodBase>().Concat(type.GetConstructors(Declared)))
            .Where(method => References(method, targetKeys));
    }

    /// <summary>
    /// Types de premier niveau dont une méthode référence l'une des <paramref name="targets"/>
    /// (<see cref="MethodsReferencing"/>) : un appel porté par un type généré par le compilateur est rattaché au type
    /// qui le déclare.
    /// </summary>
    public static IReadOnlyList<Type> TypesReferencing(
        IReadOnlyCollection<MethodInfo> targets,
        IEnumerable<Assembly> assemblies) =>
        [.. MethodsReferencing(targets, assemblies).Select(method => OutermostDeclaringType(method.DeclaringType!)).Distinct()];

    /// <summary>Type de premier niveau qui déclare <paramref name="type"/> (lui-même s'il n'est pas imbriqué).</summary>
    public static Type OutermostDeclaringType(Type type)
    {
        while (type.DeclaringType is not null)
        {
            type = type.DeclaringType;
        }

        return type;
    }

    private static bool SameMethod(MethodBase left, MethodBase right) =>
        left.Module == right.Module && left.MetadataToken == right.MetadataToken;

    private static bool References(MethodBase method, HashSet<(Module Module, int Token)> targetKeys)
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
                && targetKeys.Contains((referenced.Module, referenced.MetadataToken)))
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
