using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace DesignByContract.Analyzers
{
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class ContractAnalyzer : DiagnosticAnalyzer
    {
        private const string Category = "DesignByContract";
        private const string Ns = "DesignByContract";

        public static readonly DiagnosticDescriptor MethodNotFound = new(
            "DBC001", "Contract method not found",
            "Contract method '{0}' was not found on type '{1}'",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor MustReturnBool = new(
            "DBC002", "Contract method must return bool",
            "Contract method '{0}' must return bool",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor ParameterMismatch = new(
            "DBC003", "Contract parameter does not match",
            "Parameter '{0}' of contract method '{1}' does not match {2}",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor BadInvariant = new(
            "DBC004", "Invalid invariant method",
            "Invariant '{0}' must be a non-generic, parameterless instance method of a class that returns bool",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor MustBeStatic = new(
            "DBC005", "Contract method must be static",
            "Contract method '{0}' must be static because {1}",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor UseNameof = new(
            "DBC006", "Use nameof for contract names",
            "Use nameof({0}) instead of a string so the compiler checks the contract name",
            Category, DiagnosticSeverity.Warning, true);

        public static readonly DiagnosticDescriptor Ambiguous = new(
            "DBC007", "Contract method is ambiguous or generic",
            "Contract method '{0}' must be a single, non-generic method (no overloads)",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor BadOld = new(
            "DBC008", "Invalid Old<T> parameter",
            "Old<T> parameter '{0}' must be Old<{1}>, appear at most once, and is only allowed in postconditions of instance methods",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor NoBody = new(
            "DBC009", "Contracts need a method body",
            "Contracts cannot be placed on '{0}': {1}",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor NeedsPartial = new(
            "DBC010", "Expression contracts need a partial class",
            "Expression contract \"{0}\" needs '{1}' (and any class containing it) to be declared partial, so the expression can be compiled into a method",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor GenericExpression = new(
            "DBC011", "Expression contracts on generic methods",
            "Expression contract \"{0}\" cannot be used on generic method '{1}'; use nameof with a contract method instead",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor AddedPrecondition = new(
            "DBC012", "Overrides and implementations cannot add preconditions",
            "Precondition \"{0}\" on '{1}' strengthens the contract of '{2}'; callers using the base type or interface cannot know about it. Put it on '{2}' or remove it.",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor AddedPreconditionNoBase = new(
            "DBC013", "Precondition added to an inherited member",
            "Precondition \"{0}\" on '{1}' is not part of the contract of '{2}', which '{1}' overrides or implements; callers using '{2}' cannot know about it",
            Category, DiagnosticSeverity.Warning, true);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
            ImmutableArray.Create(MethodNotFound, MustReturnBool, ParameterMismatch, BadInvariant,
                MustBeStatic, UseNameof, Ambiguous, BadOld, NoBody, NeedsPartial, GenericExpression,
                AddedPrecondition, AddedPreconditionNoBase);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterCompilationStartAction(start =>
            {
                var requires = start.Compilation.GetTypeByMetadataName(Ns + ".RequiresAttribute");
                var ensures = start.Compilation.GetTypeByMetadataName(Ns + ".EnsuresAttribute");
                var invariant = start.Compilation.GetTypeByMetadataName(Ns + ".InvariantAttribute");
                var old = start.Compilation.GetTypeByMetadataName(Ns + ".Old`1");
                if (requires is null || ensures is null || invariant is null || old is null)
                {
                    return;
                }

                var task = start.Compilation.GetTypeByMetadataName("System.Threading.Tasks.Task");
                var taskOfT = start.Compilation.GetTypeByMetadataName("System.Threading.Tasks.Task`1");
                var types = new KnownTypes(requires, ensures, invariant, old, task, taskOfT);
                start.RegisterSymbolAction(c => AnalyzeMethod(c, types), SymbolKind.Method);
                start.RegisterSymbolAction(c => AnalyzeType(c, types), SymbolKind.NamedType);
            });
        }

        private sealed class KnownTypes
        {
            public KnownTypes(INamedTypeSymbol requires, INamedTypeSymbol ensures, INamedTypeSymbol invariant,
                INamedTypeSymbol old, INamedTypeSymbol? task, INamedTypeSymbol? taskOfT)
            {
                Requires = requires;
                Ensures = ensures;
                Invariant = invariant;
                Old = old;
                Task = task;
                TaskOfT = taskOfT;
            }

            public INamedTypeSymbol Requires { get; }
            public INamedTypeSymbol Ensures { get; }
            public INamedTypeSymbol Invariant { get; }
            public INamedTypeSymbol Old { get; }
            public INamedTypeSymbol? Task { get; }
            public INamedTypeSymbol? TaskOfT { get; }
        }

        private static void AnalyzeMethod(SymbolAnalysisContext context, KnownTypes types)
        {
            var method = (IMethodSymbol)context.Symbol;
            CheckAddedPreconditions(context, method, types);
            foreach (var attribute in method.GetAttributes())
            {
                var attributeClass = attribute.AttributeClass;
                if (SymbolEqualityComparer.Default.Equals(attributeClass, types.Invariant))
                {
                    CheckInvariant(context, method, attribute);
                }
                else if (SymbolEqualityComparer.Default.Equals(attributeClass, types.Requires))
                {
                    CheckContract(context, method, attribute, isPostcondition: false, types);
                }
                else if (SymbolEqualityComparer.Default.Equals(attributeClass, types.Ensures))
                {
                    CheckContract(context, method, attribute, isPostcondition: true, types);
                }
            }
        }

        /// <summary>
        /// An override or interface implementation inherits the contracts of the member it overrides or
        /// implements. It may add postconditions (they are combined with AND), but not preconditions:
        /// callers that only know the base type or interface could not know to satisfy them.
        /// </summary>
        private static void CheckAddedPreconditions(SymbolAnalysisContext context, IMethodSymbol method, KnownTypes types)
        {
            var requires = method.GetAttributes()
                .Where(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, types.Requires)).ToList();
            if (requires.Count == 0 || method.ContainingType.TypeKind != TypeKind.Class)
            {
                return;
            }

            var inherited = InheritedFrom(method).ToList();
            if (inherited.Count == 0)
            {
                return;
            }

            var withContracts = inherited.FirstOrDefault(m => m.GetAttributes().Any(a =>
                SymbolEqualityComparer.Default.Equals(a.AttributeClass, types.Requires)
                || SymbolEqualityComparer.Default.Equals(a.AttributeClass, types.Ensures)));
            foreach (var attribute in requires)
            {
                var location = AttributeLocation(attribute, method, argument: false);
                var name = attribute.ConstructorArguments.FirstOrDefault().Value as string ?? "";
                context.ReportDiagnostic(withContracts is not null
                    ? Diagnostic.Create(AddedPrecondition, location, name, method.Name, withContracts.ContainingType.Name + "." + withContracts.Name)
                    : Diagnostic.Create(AddedPreconditionNoBase, location, name, method.Name, inherited[0].ContainingType.Name + "." + inherited[0].Name));
            }
        }

        /// <summary>The members this method overrides (all the way up) or implements.</summary>
        internal static IEnumerable<IMethodSymbol> InheritedFrom(IMethodSymbol method)
        {
            for (var m = method.OverriddenMethod; m is not null; m = m.OverriddenMethod)
            {
                yield return m;
            }

            var type = method.ContainingType;
            foreach (var iface in type.AllInterfaces)
            {
                foreach (var member in iface.GetMembers().OfType<IMethodSymbol>())
                {
                    if (SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(member), method))
                    {
                        yield return member;
                    }
                }
            }
        }

        private static void AnalyzeType(SymbolAnalysisContext context, KnownTypes types)
        {
            var type = (INamedTypeSymbol)context.Symbol;
            foreach (var attribute in type.GetAttributes())
            {
                if (!SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, types.Invariant)
                    || attribute.ConstructorArguments.Length != 1 || attribute.ConstructorArguments[0].Value is not string expression)
                {
                    continue;
                }

                var location = AttributeLocation(attribute, type);
                if (type.TypeKind != TypeKind.Class)
                {
                    context.ReportDiagnostic(Diagnostic.Create(NoBody, location, type.Name, "contracts are supported on classes only"));
                }
                else if (!ContractSyntax.IsPartialChain(type))
                {
                    context.ReportDiagnostic(Diagnostic.Create(NeedsPartial, location, expression, type.Name));
                }
            }
        }

        private static Location AttributeLocation(AttributeData attribute, ISymbol fallback, bool argument = true)
        {
            if (attribute.ApplicationSyntaxReference?.GetSyntax() is AttributeSyntax syntax)
            {
                var arg = syntax.ArgumentList?.Arguments.FirstOrDefault();
                return argument && arg is not null ? arg.GetLocation() : syntax.GetLocation();
            }

            return fallback.Locations.FirstOrDefault() ?? Location.None;
        }

        private static void CheckInvariant(SymbolAnalysisContext context, IMethodSymbol method, AttributeData attribute)
        {
            var valid = attribute.ConstructorArguments.Length == 0
                && method.MethodKind == MethodKind.Ordinary
                && !method.IsStatic
                && !method.IsGenericMethod
                && method.Parameters.Length == 0
                && method.ReturnType.SpecialType == SpecialType.System_Boolean
                && method.ContainingType.TypeKind == TypeKind.Class;
            if (!valid)
            {
                context.ReportDiagnostic(Diagnostic.Create(BadInvariant, method.Locations.FirstOrDefault(), method.Name));
            }
        }

        private static void CheckContract(SymbolAnalysisContext context, IMethodSymbol target, AttributeData attribute,
            bool isPostcondition, KnownTypes types)
        {
            var location = AttributeLocation(attribute, target);

            if (target.ContainingType.TypeKind == TypeKind.Struct)
            {
                context.ReportDiagnostic(Diagnostic.Create(NoBody, location, target.Name, "contracts are supported on classes and interfaces only"));
                return;
            }

            if (target.ContainingType.TypeKind == TypeKind.Interface && target.IsStatic)
            {
                context.ReportDiagnostic(Diagnostic.Create(NoBody, location, target.Name, "static interface members have no implementation to check"));
                return;
            }

            if (attribute.ConstructorArguments.Length != 1 || attribute.ConstructorArguments[0].Value is not string name)
            {
                return;
            }

            var type = target.ContainingType;
            if (!ContractSyntax.IsMethodReference(attribute, type, name))
            {
                // An expression: the generator compiles it into a method, and the compiler checks it.
                if (target.IsGenericMethod)
                {
                    context.ReportDiagnostic(Diagnostic.Create(GenericExpression, location, name, target.Name));
                }
                else if (type.TypeKind != TypeKind.Interface && !ContractSyntax.IsPartialChain(type))
                {
                    context.ReportDiagnostic(Diagnostic.Create(NeedsPartial, location, name, type.Name));
                }

                return;
            }

            if (ContractSyntax.ArgumentExpression(attribute) is LiteralExpressionSyntax)
            {
                context.ReportDiagnostic(Diagnostic.Create(UseNameof, location, name));
            }

            var candidates = type.GetMembers(name).OfType<IMethodSymbol>().Where(m => m.MethodKind == MethodKind.Ordinary).ToList();
            if (candidates.Count == 0)
            {
                context.ReportDiagnostic(Diagnostic.Create(MethodNotFound, location, name, type.Name));
                return;
            }

            if (candidates.Count > 1 || candidates[0].IsGenericMethod)
            {
                context.ReportDiagnostic(Diagnostic.Create(Ambiguous, location, name));
                return;
            }

            var contract = candidates[0];
            if (contract.ReturnType.SpecialType != SpecialType.System_Boolean)
            {
                context.ReportDiagnostic(Diagnostic.Create(MustReturnBool, location, name));
            }

            if (!contract.IsStatic)
            {
                if (target.IsStatic)
                {
                    context.ReportDiagnostic(Diagnostic.Create(MustBeStatic, location, name, $"'{target.Name}' is static"));
                }
                else if (target.MethodKind == MethodKind.Constructor && !isPostcondition)
                {
                    context.ReportDiagnostic(Diagnostic.Create(MustBeStatic, location, name, "constructor preconditions run before the object exists"));
                }
            }

            var resultType = ResultType(target, types);
            var sawOld = false;
            foreach (var parameter in contract.Parameters)
            {
                if (parameter.Type is INamedTypeSymbol named
                    && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, types.Old))
                {
                    var ok = isPostcondition
                        && !sawOld
                        && !target.IsStatic
                        && target.MethodKind != MethodKind.Constructor
                        && parameter.RefKind == RefKind.None
                        && SymbolEqualityComparer.Default.Equals(named.TypeArguments[0], type);
                    sawOld = true;
                    if (!ok)
                    {
                        context.ReportDiagnostic(Diagnostic.Create(BadOld, location, parameter.Name, type.ToDisplayString()));
                    }

                    continue;
                }

                if (parameter.RefKind == RefKind.None)
                {
                    var match = target.Parameters.FirstOrDefault(p => p.Name == parameter.Name);
                    if (match is not null && match.RefKind == RefKind.None
                        && SymbolEqualityComparer.Default.Equals(match.Type, parameter.Type))
                    {
                        continue;
                    }

                    if (isPostcondition && parameter.Name == "result" && resultType is not null
                        && SymbolEqualityComparer.Default.Equals(resultType, parameter.Type))
                    {
                        continue;
                    }
                }

                var expected = isPostcondition
                    ? $"a by-value parameter of '{target.Name}' (same name and type), 'result' of its return type, or Old<{type.Name}>"
                    : $"a by-value parameter of '{target.Name}' (same name and type)";
                context.ReportDiagnostic(Diagnostic.Create(ParameterMismatch, location, parameter.Name, name, expected));
            }
        }

        private static ITypeSymbol? ResultType(IMethodSymbol target, KnownTypes types)
        {
            if (target.MethodKind == MethodKind.Constructor || target.ReturnsVoid)
            {
                return null;
            }

            var returnType = target.ReturnType;
            if (SymbolEqualityComparer.Default.Equals(returnType, types.Task))
            {
                return null;
            }

            if (returnType is INamedTypeSymbol named
                && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, types.TaskOfT))
            {
                return named.TypeArguments[0];
            }

            return returnType;
        }
    }
}
