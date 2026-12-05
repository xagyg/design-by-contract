using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DesignByContract.Analyzers
{
    /// <summary>Rules shared by the analyzer and the generator.</summary>
    internal static class ContractSyntax
    {
        /// <summary>
        /// A contract argument is a method reference when it is written as <c>nameof(...)</c>, or when it
        /// is a single identifier that names a method on the type. Anything else is an expression.
        /// </summary>
        public static bool IsMethodReference(AttributeData attribute, INamedTypeSymbol type, string text)
        {
            if (ArgumentExpression(attribute) is InvocationExpressionSyntax
                {
                    Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" },
                })
            {
                return true;
            }

            return SyntaxFacts.IsValidIdentifier(text)
                && type.GetMembers(text).OfType<IMethodSymbol>().Any(m => m.MethodKind == MethodKind.Ordinary);
        }

        public static ExpressionSyntax? ArgumentExpression(AttributeData attribute) =>
            (attribute.ApplicationSyntaxReference?.GetSyntax() as AttributeSyntax)?.ArgumentList?.Arguments.FirstOrDefault()?.Expression;

        /// <summary>True when the type and every type containing it are declared partial.</summary>
        public static bool IsPartialChain(INamedTypeSymbol type)
        {
            for (var t = type; t is not null; t = t.ContainingType)
            {
                var partial = t.DeclaringSyntaxReferences
                    .Select(r => r.GetSyntax())
                    .OfType<TypeDeclarationSyntax>()
                    .Any(d => d.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword)));
                if (!partial)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>The type a postcondition's <c>result</c> has, or null when there is none.</summary>
        public static ITypeSymbol? ResultType(IMethodSymbol target, Compilation compilation)
        {
            if (target.MethodKind == MethodKind.Constructor || target.ReturnsVoid)
            {
                return null;
            }

            var task = compilation.GetTypeByMetadataName("System.Threading.Tasks.Task");
            var taskOfT = compilation.GetTypeByMetadataName("System.Threading.Tasks.Task`1");
            if (SymbolEqualityComparer.Default.Equals(target.ReturnType, task))
            {
                return null;
            }

            if (target.ReturnType is INamedTypeSymbol named
                && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, taskOfT))
            {
                return named.TypeArguments[0];
            }

            return target.ReturnType;
        }
    }
}
