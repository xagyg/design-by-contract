using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Rocks;

internal enum SourceKind
{
    Argument,
    Result,
    Old,
    Self,
}

/// <summary>Where one argument of a contract call comes from.</summary>
internal sealed class Source
{
    public SourceKind Kind { get; set; }

    /// <summary>For <see cref="SourceKind.Argument"/>: the index of the woven method's parameter.</summary>
    public int Index { get; set; }

    /// <summary>For <see cref="SourceKind.Old"/>: the T of Old&lt;T&gt;, as seen from the woven type.</summary>
    public TypeReference OldOf { get; set; }
}

/// <summary>A contract ready to be called from a woven method.</summary>
internal sealed class ContractRef
{
    public MethodReference Callee { get; set; }

    public bool CallVirtual { get; set; }

    public List<Source> Sources { get; } = new List<Source>();

    public string Display { get; set; }

    public string Key => Callee.FullName;
}

/// <summary>
/// Finds every contract that applies to a method: its own, those of the base-class methods it
/// overrides, and those of the interface methods it implements (explicitly or implicitly).
/// </summary>
internal sealed class ContractResolver
{
    private const string Ns = "DesignByContract";
    private readonly ModuleWeaver weaver;

    public ContractResolver(ModuleWeaver weaver) => this.weaver = weaver;

    private ModuleDefinition Module => weaver.Module;

    /// <summary>Returns false after reporting an error.</summary>
    public bool Resolve(TypeDefinition type, MethodDefinition method, string attributeName, List<ContractRef> into)
    {
        var self = weaver.SelfType(type);
        var ok = AddDeclared(method, type, self, method, attributeName, into);

        if (!method.IsStatic && !method.IsConstructor)
        {
            ok &= AddInterfaces(method, type, self, method, attributeName, into);

            if (method.IsVirtual && !method.IsNewSlot)
            {
                var currentType = type;
                TypeReference currentContext = self;
                while (currentType.BaseType != null)
                {
                    var baseRef = Substitute(currentType.BaseType, currentContext);
                    var baseDef = baseRef.Resolve();
                    if (baseDef == null)
                    {
                        break;
                    }

                    var overridden = baseDef.Methods.FirstOrDefault(m => m.IsVirtual && SameSignature(m, baseRef, method));
                    if (overridden != null)
                    {
                        ok &= AddDeclared(overridden, baseDef, baseRef, method, attributeName, into);
                        ok &= AddInterfaces(overridden, baseDef, baseRef, method, attributeName, into);
                        if (overridden.IsNewSlot)
                        {
                            break;
                        }
                    }

                    currentType = baseDef;
                    currentContext = baseRef;
                }
            }
        }

        // The same contract can be reached twice (e.g. an interface implemented by a class and its base).
        var seen = new HashSet<string>();
        into.RemoveAll(c => !seen.Add(c.Key));
        return ok;
    }

    /// <summary>
    /// Makes contract methods of virtual and abstract members visible to derived classes in other
    /// assemblies (private becomes protected internal), so overrides can check inherited contracts.
    /// </summary>
    public void WidenForOverrides(TypeDefinition type)
    {
        foreach (var method in type.Methods.Where(m => (m.IsVirtual && !m.IsFinal) || m.IsAbstract))
        {
            foreach (var attribute in method.CustomAttributes.Where(a => IsAttr(a, "RequiresAttribute") || IsAttr(a, "EnsuresAttribute")))
            {
                var def = FindOnClass(type, method, (string)attribute.ConstructorArguments[0].Value, KindOf(attribute.AttributeType.Name));
                if (def != null && (def.IsPrivate || def.IsAssembly))
                {
                    def.Attributes = (def.Attributes & ~MethodAttributes.MemberAccessMask) | MethodAttributes.FamORAssem;
                }
            }
        }
    }

    private bool AddInterfaces(MethodDefinition impl, TypeDefinition implType, TypeReference implContext,
        MethodDefinition target, string attributeName, List<ContractRef> into)
    {
        var ok = true;
        foreach (var implementation in implType.Interfaces)
        {
            var ifaceRef = Substitute(implementation.InterfaceType, implContext);
            var ifaceDef = ifaceRef.Resolve();
            if (ifaceDef == null)
            {
                continue;
            }

            foreach (var ifaceMethod in ifaceDef.Methods.Where(m => !m.IsStatic && m.CustomAttributes.Any(a => IsAttr(a, attributeName))))
            {
                if (Implements(impl, implType, ifaceMethod, ifaceRef))
                {
                    ok &= AddDeclared(ifaceMethod, ifaceDef, ifaceRef, target, attributeName, into);
                }
            }
        }

        return ok;
    }

    private bool Implements(MethodDefinition impl, TypeDefinition implType, MethodDefinition ifaceMethod, TypeReference ifaceRef)
    {
        bool IsExplicitFor(MethodDefinition m) => m.Overrides.Any(o =>
            o.Name == ifaceMethod.Name && o.DeclaringType.Resolve()?.FullName == ifaceMethod.DeclaringType.FullName
            && o.Resolve()?.FullName == ifaceMethod.FullName);

        if (IsExplicitFor(impl))
        {
            return true;
        }

        return impl.Name == ifaceMethod.Name && impl.IsPublic && impl.IsVirtual
            && SameSignature(ifaceMethod, ifaceRef, impl)
            && !implType.Methods.Any(IsExplicitFor);
    }

    /// <summary>Adds the contracts declared by attributes on <paramref name="declaredOn"/>.</summary>
    private bool AddDeclared(MethodDefinition declaredOn, TypeDefinition declaringType, TypeReference declaringContext,
        MethodDefinition target, string attributeName, List<ContractRef> into)
    {
        var kind = KindOf(attributeName);
        foreach (var attribute in declaredOn.CustomAttributes.Where(a => IsAttr(a, attributeName)))
        {
            var text = (string)attribute.ConstructorArguments[0].Value;
            MethodDefinition def;
            TypeReference callContext = declaringContext;
            var isHelper = false;
            if (declaringType.IsInterface && !declaringType.Methods.Any(m => m.Name == text && !m.IsConstructor))
            {
                var helper = FindHelper(declaringType);
                def = helper?.Methods.SingleOrDefault(m => IsGeneratedFor(m, kind, text, declaredOn));
                if (def != null && declaringContext is GenericInstanceType git)
                {
                    callContext = helper.MakeGenericInstanceType(git.GenericArguments.ToArray());
                }
                else
                {
                    callContext = helper;
                }

                isHelper = true;
            }
            else
            {
                def = FindOnClass(declaringType, declaredOn, text, kind);
            }

            if (def == null || def.HasGenericParameters || def.ReturnType.MetadataType != MetadataType.Boolean)
            {
                weaver.WriteError($"DesignByContract: could not find a method returning bool for contract \"{text}\" on " +
                    $"'{declaredOn.FullName}' (woven into '{target.FullName}'). Named contracts must be a single, non-generic method " +
                    "on the same type; expression contracts need the class to be partial and the DesignByContract analyzer enabled.");
                return false;
            }

            var contract = new ContractRef
            {
                Callee = MakeCallee(def, callContext),
                CallVirtual = !def.IsStatic && def.IsVirtual,
                Display = ModuleWeaver.DisplayName(def),
            };

            for (var i = 0; i < def.Parameters.Count; i++)
            {
                var parameter = def.Parameters[i];
                if (isHelper && i == 0)
                {
                    contract.Sources.Add(new Source { Kind = SourceKind.Self });
                    continue;
                }

                if (IsOld(parameter.ParameterType))
                {
                    var oldOf = ((GenericInstanceType)parameter.ParameterType).GenericArguments[0];
                    contract.Sources.Add(new Source { Kind = SourceKind.Old, OldOf = Import(Substitute(oldOf, callContext)) });
                    continue;
                }

                // Parameters are matched by name on the declaring method, then by position on the
                // woven method, so an implementation may rename its parameters.
                var index = declaredOn.Parameters.ToList().FindIndex(p => p.Name == parameter.Name && !p.ParameterType.IsByReference);
                if (index >= 0 && index < target.Parameters.Count)
                {
                    contract.Sources.Add(new Source { Kind = SourceKind.Argument, Index = index });
                }
                else if (parameter.Name == "result" && target.ReturnType.MetadataType != MetadataType.Void)
                {
                    contract.Sources.Add(new Source { Kind = SourceKind.Result });
                }
                else
                {
                    weaver.WriteError($"DesignByContract: parameter '{parameter.Name}' of contract \"{contract.Display}\" does not match '{declaredOn.FullName}'.");
                    return false;
                }
            }

            into.Add(contract);
        }

        return true;
    }

    private static MethodDefinition FindOnClass(TypeDefinition type, MethodDefinition declaredOn, string text, int kind)
    {
        var named = type.Methods.Where(m => m.Name == text && !m.IsConstructor).ToList();
        if (named.Count > 0)
        {
            return named.Count == 1 ? named[0] : null;
        }

        var generated = type.Methods.Where(m => IsGeneratedFor(m, kind, text, declaredOn)).ToList();
        return generated.Count == 1 ? generated[0] : null;
    }

    /// <summary>The generated helper class holding an interface's expression contracts.</summary>
    private static TypeDefinition FindHelper(TypeDefinition iface)
    {
        var names = new List<string>();
        var outer = iface;
        for (var t = iface; t != null; t = t.DeclaringType)
        {
            names.Insert(0, StripArity(t.Name));
            outer = t;
        }

        var arity = iface.GenericParameters.Count;
        var name = string.Join("_", names) + "__DbcContracts" + (arity > 0 ? "`" + arity : "");
        var fullName = string.IsNullOrEmpty(outer.Namespace) ? name : outer.Namespace + "." + name;
        return iface.Module.GetType(fullName);
    }

    private static string StripArity(string name)
    {
        var tick = name.IndexOf('`');
        return tick < 0 ? name : name.Substring(0, tick);
    }

    /// <summary>
    /// True when <paramref name="candidate"/> was generated from <paramref name="expression"/> for
    /// <paramref name="declaredOn"/>: same kind, member and text, and its parameters are exactly the
    /// member's by-value parameters, plus optionally __self, result and Old&lt;T&gt;.
    /// </summary>
    private static bool IsGeneratedFor(MethodDefinition candidate, int kind, string expression, MethodDefinition declaredOn)
    {
        var marker = candidate.CustomAttributes.FirstOrDefault(a => IsAttr(a, "GeneratedContractAttribute"));
        if (marker == null || Convert.ToInt32(marker.ConstructorArguments[0].Value) != kind
            || (string)marker.ConstructorArguments[1].Value != declaredOn.Name
            || (string)marker.ConstructorArguments[2].Value != expression)
        {
            return false;
        }

        var expected = declaredOn.Parameters.Where(p => !p.ParameterType.IsByReference)
            .Select(p => p.Name + ":" + p.ParameterType.FullName).OrderBy(x => x, StringComparer.Ordinal);
        var actual = candidate.Parameters
            .Where(p => !IsOld(p.ParameterType) && p.Name != "__self")
            .Where(p => p.Name != "result" || declaredOn.Parameters.Any(t => t.Name == "result"))
            .Select(p => p.Name + ":" + p.ParameterType.FullName).OrderBy(x => x, StringComparer.Ordinal);
        return expected.SequenceEqual(actual);
    }

    /// <summary>
    /// True when <paramref name="candidate"/>, declared on the type seen as <paramref name="context"/>,
    /// has the same name and parameter types as <paramref name="target"/>.
    /// </summary>
    private static bool SameSignature(MethodDefinition candidate, TypeReference context, MethodDefinition target)
    {
        if (candidate.Name != target.Name || candidate.Parameters.Count != target.Parameters.Count
            || candidate.GenericParameters.Count != target.GenericParameters.Count)
        {
            return false;
        }

        for (var i = 0; i < candidate.Parameters.Count; i++)
        {
            if (Substitute(candidate.Parameters[i].ParameterType, context).FullName != target.Parameters[i].ParameterType.FullName)
            {
                return false;
            }
        }

        return true;
    }

    private MethodReference MakeCallee(MethodDefinition def, TypeReference context)
    {
        if (context is GenericInstanceType git)
        {
            var host = def.DeclaringType.Module == Module ? (MethodReference)def : Module.ImportReference(def);
            return host.MakeHostGeneric(git.GenericArguments.Select(Import).ToArray());
        }

        return def.DeclaringType.Module == Module ? def : Module.ImportReference(def);
    }

    /// <summary>Replaces the type's generic parameters with the arguments of <paramref name="context"/>.</summary>
    internal static TypeReference Substitute(TypeReference type, TypeReference context)
    {
        if (!(context is GenericInstanceType instance))
        {
            return type;
        }

        switch (type)
        {
            case GenericParameter p when p.Type == GenericParameterType.Type && p.Position < instance.GenericArguments.Count:
                return instance.GenericArguments[p.Position];
            case GenericInstanceType g:
                var result = new GenericInstanceType(g.ElementType);
                foreach (var argument in g.GenericArguments)
                {
                    result.GenericArguments.Add(Substitute(argument, context));
                }

                return result;
            case ArrayType a:
                return new ArrayType(Substitute(a.ElementType, context), a.Rank);
            case ByReferenceType r:
                return new ByReferenceType(Substitute(r.ElementType, context));
            default:
                return type;
        }
    }

    internal TypeReference Import(TypeReference type)
    {
        switch (type)
        {
            case GenericParameter _:
                return type;
            case GenericInstanceType g:
                var result = new GenericInstanceType(Import(g.ElementType));
                foreach (var argument in g.GenericArguments)
                {
                    result.GenericArguments.Add(Import(argument));
                }

                return result;
            case ArrayType a:
                return new ArrayType(Import(a.ElementType), a.Rank);
            default:
                return type.Module == Module ? type : Module.ImportReference(type);
        }
    }

    internal static bool IsOld(TypeReference type) =>
        type is GenericInstanceType git && git.ElementType.FullName == Ns + ".Old`1";

    private static int KindOf(string attributeName) => attributeName == "RequiresAttribute" ? 0 : 1;

    private static bool IsAttr(CustomAttribute attribute, string name) =>
        attribute.AttributeType.Name == name && attribute.AttributeType.Namespace == Ns;
}
