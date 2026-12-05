using System;
using System.Collections.Generic;
using System.Linq;
using Fody;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

/// <summary>
/// Fody add-in that weaves DesignByContract checks into the assembly being built.
/// </summary>
public sealed class ModuleWeaver : BaseModuleWeaver
{
    internal const string InvariantCoreName = "<DbC>InvariantCore";
    private const string Ns = "DesignByContract";

    private ContractLevel level;
    private RuntimeRefs rt;
    private readonly Dictionary<TypeDefinition, MethodDefinition> invariantCores = new Dictionary<TypeDefinition, MethodDefinition>();
    private readonly HashSet<TypeDefinition> visited = new HashSet<TypeDefinition>();
    private int helperCounter;

    public override IEnumerable<string> GetAssembliesForScanning()
    {
        yield return "netstandard";
        yield return "mscorlib";
        yield return "System.Runtime";
        yield return "System.Private.CoreLib";
        yield return "System.Threading.Tasks";
        yield return Ns;
    }

    public override bool ShouldCleanReference => false;

    public override void Execute()
    {
        if (!TryReadLevel(out level))
        {
            return;
        }

        if (level == ContractLevel.None)
        {
            WriteInfo("DesignByContract: ContractLevel is None, no checks woven.");
            return;
        }

        rt = new RuntimeRefs(this);
        var woven = 0;
        foreach (var type in ModuleDefinition.GetTypes().ToList())
        {
            woven += ProcessType(type);
        }

        WriteInfo($"DesignByContract: wove contracts into {woven} member(s) at level {level}.");
    }

    private bool TryReadLevel(out ContractLevel result)
    {
        result = ContractLevel.All;
        string text = Config?.Attribute("Level")?.Value;
        if (string.IsNullOrEmpty(text))
        {
            var constant = DefineConstants?.FirstOrDefault(c => c.StartsWith("DBC_LEVEL_", StringComparison.OrdinalIgnoreCase));
            text = constant?.Substring("DBC_LEVEL_".Length);
        }

        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        if (Enum.TryParse(text, ignoreCase: true, out result) && Enum.IsDefined(typeof(ContractLevel), result))
        {
            return true;
        }

        WriteError($"DesignByContract: unknown ContractLevel '{text}'. Use None, Preconditions, PreAndPost or All.");
        return false;
    }

    // ---------------------------------------------------------------- types

    private int ProcessType(TypeDefinition type)
    {
        var hasContracts = type.Methods.Any(m => HasAttr(m, "RequiresAttribute") || HasAttr(m, "EnsuresAttribute") || HasAttr(m, "InvariantAttribute"));
        if (type.IsInterface || type.IsValueType)
        {
            if (hasContracts)
            {
                WriteError($"DesignByContract: contracts on '{type.FullName}' are not supported; only classes can have contracts.");
            }

            return 0;
        }

        var core = level == ContractLevel.All ? EnsureInvariantCore(type) : null;

        var contractNames = new HashSet<string>(type.Methods
            .SelectMany(m => m.CustomAttributes)
            .Where(a => IsAttr(a, "RequiresAttribute") || IsAttr(a, "EnsuresAttribute"))
            .Select(a => a.ConstructorArguments[0].Value as string)
            .Where(n => n != null));

        var count = 0;
        foreach (var method in type.Methods.ToList())
        {
            if (method == core || method.Name.StartsWith("<DbC>", StringComparison.Ordinal))
            {
                continue;
            }

            var pre = level >= ContractLevel.Preconditions ? Contracts(method, "RequiresAttribute") : new List<MethodDefinition>();
            var post = level >= ContractLevel.PreAndPost ? Contracts(method, "EnsuresAttribute") : new List<MethodDefinition>();
            if (pre == null || post == null)
            {
                continue;
            }

            var invariant = core != null && ChecksInvariant(method, contractNames);
            if (pre.Count == 0 && post.Count == 0 && !invariant)
            {
                continue;
            }

            if (!method.HasBody)
            {
                WriteError($"DesignByContract: '{method.FullName}' has contracts but no body.");
                continue;
            }

            new MethodWeaver(this, rt, type, method, pre, post, invariant ? core : null).Weave();
            count++;
        }

        return count;
    }

    /// <summary>
    /// Creates (once per type) a protected virtual method that checks this type's invariants after
    /// calling the base type's. Returns null when neither the type nor any woven base has invariants.
    /// </summary>
    private MethodDefinition EnsureInvariantCore(TypeDefinition type)
    {
        if (invariantCores.TryGetValue(type, out var existing))
        {
            return existing;
        }

        if (!visited.Add(type))
        {
            return null;
        }

        MethodReference baseCore = null;
        var baseRef = type.BaseType;
        var baseDef = baseRef?.Resolve();
        if (baseDef != null)
        {
            MethodDefinition baseCoreDef = baseDef.Module == ModuleDefinition
                ? EnsureInvariantCore(baseDef)
                : baseDef.Methods.FirstOrDefault(m => m.Name == InvariantCoreName);
            if (baseCoreDef != null)
            {
                baseCore = new MethodReference(InvariantCoreName, TypeSystem.VoidReference, ModuleDefinition.ImportReference(baseRef)) { HasThis = true };
                baseCore.Parameters.Add(new ParameterDefinition(TypeSystem.StringReference));
            }
        }

        var invariants = type.Methods.Where(m => HasAttr(m, "InvariantAttribute")).ToList();
        foreach (var inv in invariants.ToList())
        {
            if (inv.IsStatic || inv.HasParameters || inv.HasGenericParameters || inv.ReturnType.MetadataType != MetadataType.Boolean)
            {
                WriteError($"DesignByContract: invariant '{inv.FullName}' must be a parameterless instance method returning bool.");
                invariants.Remove(inv);
            }
        }

        if (invariants.Count == 0 && baseCore == null)
        {
            return null;
        }

        var attributes = MethodAttributes.Family | MethodAttributes.Virtual | MethodAttributes.HideBySig;
        if (baseCore == null)
        {
            attributes |= MethodAttributes.NewSlot;
        }

        var core = new MethodDefinition(InvariantCoreName, attributes, TypeSystem.VoidReference);
        var member = new ParameterDefinition("member", ParameterAttributes.None, TypeSystem.StringReference);
        core.Parameters.Add(member);
        var il = core.Body.GetILProcessor();
        if (baseCore != null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, baseCore);
        }

        foreach (var inv in invariants)
        {
            var next = il.Create(OpCodes.Nop);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(inv.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, SelfRef(type, inv));
            il.Emit(OpCodes.Brtrue, next);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, DisplayName(inv));
            il.Emit(OpCodes.Call, rt.InvariantFailed);
            il.Append(next);
        }

        il.Emit(OpCodes.Ret);
        core.Body.OptimizeMacros();
        type.Methods.Add(core);
        invariantCores[type] = core;
        return core;
    }

    private bool ChecksInvariant(MethodDefinition method, HashSet<string> contractNames)
    {
        if (method.IsStatic || !method.HasBody)
        {
            return false;
        }

        if (method.IsConstructor)
        {
            return true;
        }

        if (!method.IsPublic || method.IsGetter || contractNames.Contains(method.Name)
            || HasAttr(method, "InvariantAttribute") || HasAttr(method, "SkipInvariantAttribute")
            || (!method.IsSetter && method.CustomAttributes.Any(a => a.AttributeType.Name == "CompilerGeneratedAttribute")))
        {
            return false;
        }

        if (method.IsVirtual && method.Parameters.Count <= 1
            && (method.Name == "ToString" || method.Name == "GetHashCode" || method.Name == "Equals" || method.Name == "Finalize"))
        {
            return false;
        }

        if (method.IsSetter || method.IsAddOn || method.IsRemoveOn)
        {
            var owner = method.DeclaringType.Properties.FirstOrDefault(p => p.SetMethod == method);
            if (owner != null && owner.CustomAttributes.Any(a => IsAttr(a, "SkipInvariantAttribute")))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Resolves the contract methods named by the attributes, or null after reporting an error.</summary>
    private List<MethodDefinition> Contracts(MethodDefinition method, string attributeName)
    {
        var result = new List<MethodDefinition>();
        foreach (var attribute in method.CustomAttributes.Where(a => IsAttr(a, attributeName)))
        {
            var name = attribute.ConstructorArguments[0].Value as string;
            var candidates = method.DeclaringType.Methods.Where(m => m.Name == name && !m.IsConstructor).ToList();
            if (candidates.Count == 0)
            {
                // Not a method name, so an expression: find the method the source generator made from it.
                var kind = attributeName == "RequiresAttribute" ? 0 : 1;
                candidates = method.DeclaringType.Methods.Where(m => IsGeneratedFor(m, kind, name, method)).ToList();
                if (candidates.Count != 1)
                {
                    WriteError($"DesignByContract: no compiled method found for expression contract \"{name}\" on '{method.FullName}'. " +
                        "Is the class partial, and is the DesignByContract analyzer enabled?");
                    return null;
                }
            }

            if (candidates.Count != 1 || candidates[0].HasGenericParameters || candidates[0].ReturnType.MetadataType != MetadataType.Boolean)
            {
                WriteError($"DesignByContract: contract '{name}' on '{method.FullName}' must name exactly one non-generic method returning bool on the same type.");
                return null;
            }

            result.Add(candidates[0]);
        }

        return result;
    }

    /// <summary>
    /// True when <paramref name="candidate"/> was generated from <paramref name="expression"/> for
    /// <paramref name="target"/>: same kind and text, and its parameters are exactly the target's
    /// by-value parameters, plus optionally result and Old&lt;T&gt;.
    /// </summary>
    private static bool IsGeneratedFor(MethodDefinition candidate, int kind, string expression, MethodDefinition target)
    {
        var marker = candidate.CustomAttributes.FirstOrDefault(a => IsAttr(a, "GeneratedContractAttribute"));
        if (marker == null || Convert.ToInt32(marker.ConstructorArguments[0].Value) != kind
            || (string)marker.ConstructorArguments[1].Value != target.Name
            || (string)marker.ConstructorArguments[2].Value != expression)
        {
            return false;
        }

        var expected = target.Parameters.Where(p => !p.ParameterType.IsByReference)
            .Select(p => p.Name + ":" + p.ParameterType.FullName).OrderBy(x => x, StringComparer.Ordinal);
        var actual = candidate.Parameters
            .Where(p => !(p.ParameterType is GenericInstanceType git && git.ElementType.FullName == Ns + ".Old`1"))
            .Where(p => p.Name != "result" || target.Parameters.Any(t => t.Name == "result"))
            .Select(p => p.Name + ":" + p.ParameterType.FullName).OrderBy(x => x, StringComparer.Ordinal);
        return expected.SequenceEqual(actual);
    }

    /// <summary>The name shown in violation messages: the expression for generated contracts.</summary>
    internal static string DisplayName(MethodDefinition contract)
    {
        var marker = contract.CustomAttributes.FirstOrDefault(a => IsAttr(a, "GeneratedContractAttribute"));
        return marker != null ? (string)marker.ConstructorArguments[2].Value : contract.Name;
    }

    internal static bool HasAttr(ICustomAttributeProvider provider, string name) =>
        provider.CustomAttributes.Any(a => IsAttr(a, name));

    private static bool IsAttr(CustomAttribute attribute, string name) =>
        attribute.AttributeType.Name == name && attribute.AttributeType.Namespace == Ns;

    /// <summary>A reference to a member of <paramref name="type"/> usable from inside that type (handles generic types).</summary>
    internal MethodReference SelfRef(TypeDefinition type, MethodDefinition method)
    {
        if (!type.HasGenericParameters)
        {
            return method;
        }

        return ModuleDefinition.ImportReference(method).MakeHostGeneric(type.GenericParameters.Cast<TypeReference>().ToArray());
    }

    internal TypeReference SelfType(TypeDefinition type) =>
        type.HasGenericParameters ? type.MakeGenericInstanceType(type.GenericParameters.Cast<TypeReference>().ToArray()) : (TypeReference)type;

    internal new void WriteError(string message) => base.WriteError(message);

    internal ModuleDefinition Module => ModuleDefinition;

    internal Fody.TypeSystem Types => TypeSystem;

    internal TypeDefinition FindTypeDef(string name) => FindTypeDefinition(name);

    internal int NextHelperId() => ++helperCounter;
}

internal enum ContractLevel
{
    None = 0,
    Preconditions = 1,
    PreAndPost = 2,
    All = 3,
}
