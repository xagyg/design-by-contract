using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DesignByContract.Analyzers
{
    /// <summary>
    /// Turns each expression contract, such as <c>[Requires("amount &gt; 0")]</c>, into a private method on
    /// the (partial) class, so the compiler type-checks the expression. A <c>#line</c> directive maps
    /// compiler errors back onto the attribute's string. The weaver then calls the generated method
    /// exactly like a named contract method.
    /// </summary>
    [Generator(LanguageNames.CSharp)]
    public sealed class ContractExpressionGenerator : IIncrementalGenerator
    {
        private const string Ns = "DesignByContract";

        private static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
            .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var requires = context.SyntaxProvider.ForAttributeWithMetadataName(Ns + ".RequiresAttribute",
                    static (node, _) => node is BaseMethodDeclarationSyntax,
                    static (ctx, ct) => ForMethod(ctx, Kind.Requires, ct))
                .SelectMany(static (items, _) => items);
            var ensures = context.SyntaxProvider.ForAttributeWithMetadataName(Ns + ".EnsuresAttribute",
                    static (node, _) => node is BaseMethodDeclarationSyntax,
                    static (ctx, ct) => ForMethod(ctx, Kind.Ensures, ct))
                .SelectMany(static (items, _) => items);
            var invariants = context.SyntaxProvider.ForAttributeWithMetadataName(Ns + ".InvariantAttribute",
                    static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                    static (ctx, ct) => ForType(ctx, ct))
                .SelectMany(static (items, _) => items);

            var all = requires.Collect().Combine(ensures.Collect()).Combine(invariants.Collect());
            context.RegisterSourceOutput(all, static (spc, input) =>
            {
                var items = input.Left.Left.Concat(input.Left.Right).Concat(input.Right);
                foreach (var group in items.GroupBy(i => i.TypeKey))
                {
                    spc.AddSource(HintName(group.Key), Emit(group.OrderBy(i => i.Order, StringComparer.Ordinal).ToList()));
                }
            });
        }

        private enum Kind
        {
            Requires,
            Ensures,
            Invariant,
        }

        /// <summary>Everything needed to emit one contract method; plain strings so it caches well.</summary>
        private sealed record Item(
            string TypeKey,
            string Namespace,
            string TypeOpen,
            int TypeDepth,
            Kind Kind,
            string TargetName,
            string Expression,
            bool IsStatic,
            string Parameters,
            string OldPrologue,
            string LineDirective,
            string Order,
            string Body,
            string Modifier);

        private static ImmutableArray<Item> ForMethod(GeneratorAttributeSyntaxContext ctx, Kind kind, CancellationToken ct)
        {
            if (ctx.TargetSymbol is not IMethodSymbol method || method.IsGenericMethod)
            {
                return ImmutableArray<Item>.Empty;
            }

            var type = method.ContainingType;
            if (type.TypeKind == TypeKind.Interface)
            {
                return ForInterfaceMethod(ctx, method, kind, ct);
            }

            if (type.TypeKind != TypeKind.Class || !ContractSyntax.IsPartialChain(type))
            {
                return ImmutableArray<Item>.Empty;
            }

            var builder = ImmutableArray.CreateBuilder<Item>();
            foreach (var attribute in ctx.Attributes)
            {
                ct.ThrowIfCancellationRequested();
                if (attribute.ConstructorArguments.Length != 1 || attribute.ConstructorArguments[0].Value is not string text
                    || ContractSyntax.IsMethodReference(attribute, type, text))
                {
                    continue;
                }

                var isCtor = method.MethodKind == MethodKind.Constructor;
                var isStatic = method.IsStatic || (isCtor && kind == Kind.Requires);
                var parameters = method.Parameters
                    .Where(p => p.RefKind == RefKind.None)
                    .Select(p => $"{p.Type.ToDisplayString(TypeFormat)} {Escape(p.Name)}")
                    .ToList();

                var oldPrologue = "";
                if (kind == Kind.Ensures)
                {
                    var identifiers = Identifiers(text);
                    var resultType = ContractSyntax.ResultType(method, ctx.SemanticModel.Compilation);
                    if (resultType is not null && identifiers.Contains("result") && method.Parameters.All(p => p.Name != "result"))
                    {
                        parameters.Add($"{resultType.ToDisplayString(TypeFormat)} result");
                    }

                    if (!isStatic && !isCtor && identifiers.Contains("old") && method.Parameters.All(p => p.Name != "old"))
                    {
                        var self = type.ToDisplayString(TypeFormat);
                        parameters.Add($"global::DesignByContract.Old<{self}> __old");
                        oldPrologue = $"var old = __old.Value;";
                    }
                }

                builder.Add(new Item(
                    TypeKey(type), Namespace(type), TypeOpen(type), Depth(type), kind,
                    method.MetadataName, text, isStatic, string.Join(", ", parameters), oldPrologue,
                    LineDirective(attribute), Order(attribute), text, "private"));
            }

            return builder.ToImmutable();
        }

        /// <summary>
        /// Interface contracts are compiled into public static methods of a generated helper class
        /// (InterfaceName__DbcContracts), taking the instance as <c>__self</c>. References to the interface's
        /// members are rewritten to go through <c>__self</c>. Every implementing class calls these.
        /// </summary>
        private static ImmutableArray<Item> ForInterfaceMethod(GeneratorAttributeSyntaxContext ctx, IMethodSymbol method, Kind kind, CancellationToken ct)
        {
            var iface = method.ContainingType;
            if (method.IsStatic)
            {
                return ImmutableArray<Item>.Empty;
            }

            var self = iface.ToDisplayString(TypeFormat);
            var members = new Dictionary<string, bool>();
            foreach (var t in new[] { iface }.Concat(iface.AllInterfaces))
            {
                foreach (var m in t.GetMembers())
                {
                    if (m is IMethodSymbol { MethodKind: not MethodKind.Ordinary })
                    {
                        continue;
                    }

                    members[m.Name] = m.IsStatic;
                }
            }

            var builder = ImmutableArray.CreateBuilder<Item>();
            foreach (var attribute in ctx.Attributes)
            {
                ct.ThrowIfCancellationRequested();
                if (attribute.ConstructorArguments.Length != 1 || attribute.ConstructorArguments[0].Value is not string text
                    || ContractSyntax.IsMethodReference(attribute, iface, text))
                {
                    continue;
                }

                var parameterNames = new HashSet<string>(method.Parameters.Select(p => p.Name));
                var parameters = new List<string> { $"{self} __self" };
                parameters.AddRange(method.Parameters
                    .Where(p => p.RefKind == RefKind.None)
                    .Select(p => $"{p.Type.ToDisplayString(TypeFormat)} {Escape(p.Name)}"));

                var oldPrologue = "";
                if (kind == Kind.Ensures)
                {
                    var identifiers = Identifiers(text);
                    var resultType = ContractSyntax.ResultType(method, ctx.SemanticModel.Compilation);
                    if (resultType is not null && identifiers.Contains("result") && !parameterNames.Contains("result"))
                    {
                        parameters.Add($"{resultType.ToDisplayString(TypeFormat)} result");
                        parameterNames.Add("result");
                    }

                    if (identifiers.Contains("old") && !parameterNames.Contains("old"))
                    {
                        parameters.Add($"global::DesignByContract.Old<{self}> __old");
                        oldPrologue = "var old = __old.Value;";
                        parameterNames.Add("old");
                    }
                }

                var body = new SelfRewriter(members, parameterNames, self)
                    .Visit(SyntaxFactory.ParseExpression(text)).ToFullString();

                builder.Add(new Item(
                    HelperKey(iface), Namespace(iface), HelperOpen(iface), 1, kind,
                    method.MetadataName, text, true, string.Join(", ", parameters), oldPrologue,
                    LineOnlyDirective(attribute), Order(attribute), body, "public"));
            }

            return builder.ToImmutable();
        }

        /// <summary>Rewrites <c>Balance</c> to <c>__self.Balance</c> and <c>this</c> to <c>__self</c>.</summary>
        private sealed class SelfRewriter : CSharpSyntaxRewriter
        {
            private readonly Dictionary<string, bool> members;
            private readonly HashSet<string> locals;
            private readonly string self;

            public SelfRewriter(Dictionary<string, bool> members, HashSet<string> locals, string self)
            {
                this.members = members;
                this.locals = locals;
                this.self = self;
            }

            public override SyntaxNode? VisitThisExpression(ThisExpressionSyntax node) =>
                SyntaxFactory.IdentifierName("__self").WithTriviaFrom(node);

            public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
            {
                var name = node.Identifier.ValueText;
                var isMemberName = node.Parent switch
                {
                    MemberAccessExpressionSyntax access => access.Name == node,
                    MemberBindingExpressionSyntax => true,
                    NameColonSyntax or NameEqualsSyntax => true,
                    QualifiedNameSyntax qualified => qualified.Right == node,
                    _ => false,
                };
                if (isMemberName || locals.Contains(name) || !members.TryGetValue(name, out var isStatic))
                {
                    return node;
                }

                var receiver = isStatic ? self : "__self";
                return SyntaxFactory.ParseExpression($"{receiver}.{name}").WithTriviaFrom(node);
            }
        }

        private static string HelperName(INamedTypeSymbol iface)
        {
            var names = new List<string>();
            for (var t = iface; t is not null; t = t.ContainingType)
            {
                names.Insert(0, t.Name);
            }

            return string.Join("_", names) + "__DbcContracts";
        }

        private static List<ITypeParameterSymbol> AllTypeParameters(INamedTypeSymbol type)
        {
            var result = new List<ITypeParameterSymbol>();
            for (var t = type; t is not null; t = t.ContainingType)
            {
                result.InsertRange(0, t.TypeParameters);
            }

            return result;
        }

        private static string HelperKey(INamedTypeSymbol iface) => Namespace(iface) + "." + HelperName(iface);

        private static string HelperOpen(INamedTypeSymbol iface)
        {
            var isPublic = true;
            for (var t = iface; t is not null; t = t.ContainingType)
            {
                isPublic &= t.DeclaredAccessibility == Accessibility.Public;
            }

            var sb = new StringBuilder();
            sb.AppendLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
            sb.Append(isPublic ? "public" : "internal").Append(" static class ").Append(HelperName(iface));
            var typeParameters = AllTypeParameters(iface);
            if (typeParameters.Count > 0)
            {
                sb.Append('<').Append(string.Join(", ", typeParameters.Select(p => Escape(p.Name)))).Append('>');
            }

            sb.AppendLine().AppendLine("{");
            return sb.ToString();
        }

        private static string LineOnlyDirective(AttributeData attribute)
        {
            var span = ContractSyntax.ArgumentExpression(attribute)?.GetLocation().GetLineSpan();
            if (span is not { IsValid: true } s || string.IsNullOrEmpty(s.Path))
            {
                return "";
            }

            return $"#line {s.StartLinePosition.Line + 1} \"{s.Path.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
        }

        private static ImmutableArray<Item> ForType(GeneratorAttributeSyntaxContext ctx, CancellationToken ct)
        {
            if (ctx.TargetSymbol is not INamedTypeSymbol type || type.TypeKind != TypeKind.Class || !ContractSyntax.IsPartialChain(type))
            {
                return ImmutableArray<Item>.Empty;
            }

            var builder = ImmutableArray.CreateBuilder<Item>();
            foreach (var attribute in ctx.Attributes)
            {
                ct.ThrowIfCancellationRequested();
                if (attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is string text)
                {
                    builder.Add(new Item(TypeKey(type), Namespace(type), TypeOpen(type), Depth(type), Kind.Invariant,
                        "Invariant", text, false, "", "", LineDirective(attribute), Order(attribute), text, "private"));
                }
            }

            return builder.ToImmutable();
        }

        private static string Emit(List<Item> items)
        {
            var first = items[0];
            var sb = new StringBuilder();
            sb.AppendLine("// <auto-generated>Generated by DesignByContract from expression contracts.</auto-generated>");
            sb.AppendLine("#nullable enable");
            sb.AppendLine("#pragma warning disable");
            if (first.Namespace.Length > 0)
            {
                sb.Append("namespace ").Append(first.Namespace).AppendLine();
                sb.AppendLine("{");
            }

            sb.Append(first.TypeOpen);
            var index = 0;
            foreach (var item in items)
            {
                var kind = item.Kind switch
                {
                    Kind.Requires => "Precondition",
                    Kind.Ensures => "Postcondition",
                    _ => "Invariant",
                };
                var literal = SymbolDisplay.FormatLiteral(item.Expression, quote: true);
                if (item.Kind == Kind.Invariant)
                {
                    sb.AppendLine("    [global::DesignByContract.Invariant]");
                }

                sb.AppendLine($"    [global::DesignByContract.GeneratedContract(global::DesignByContract.ContractKind.{kind}, {SymbolDisplay.FormatLiteral(item.TargetName, true)}, {literal})]");
                sb.AppendLine("    [global::System.Diagnostics.DebuggerNonUserCode]");
                sb.AppendLine($"    {item.Modifier} {(item.IsStatic ? "static " : "")}bool __Dbc_{item.Kind}_{Identifier(item.TargetName)}_{index++}({item.Parameters})");
                sb.AppendLine("    {");
                if (item.OldPrologue.Length > 0)
                {
                    sb.AppendLine("        " + item.OldPrologue);
                }

                if (item.LineDirective.Length > 0)
                {
                    sb.AppendLine(item.LineDirective);
                }

                sb.Append(ReturnPrefix).Append(item.Body).AppendLine(");");
                if (item.LineDirective.Length > 0)
                {
                    sb.AppendLine("#line default");
                }

                sb.AppendLine("    }");
                sb.AppendLine();
            }

            for (var i = 0; i < first.TypeDepth; i++)
            {
                sb.AppendLine("}");
            }

            if (first.Namespace.Length > 0)
            {
                sb.AppendLine("}");
            }

            return sb.ToString();
        }

        private const string ReturnPrefix = "        return (";

        /// <summary>
        /// Maps the generated expression onto the string in the attribute, so a compile error in the
        /// expression is reported on the attribute. Only for plain "..." strings without escapes, where
        /// columns line up exactly; otherwise the error points at the attribute's line.
        /// </summary>
        private static string LineDirective(AttributeData attribute)
        {
            if (ContractSyntax.ArgumentExpression(attribute) is not LiteralExpressionSyntax literal)
            {
                return "";
            }

            var span = literal.GetLocation().GetLineSpan();
            if (!span.IsValid || string.IsNullOrEmpty(span.Path))
            {
                return "";
            }

            var path = span.Path.Replace("\\", "\\\\").Replace("\"", "\\\"");
            var token = literal.Token;
            var line = span.StartLinePosition.Line + 1;
            var plain = token.Text.Length == token.ValueText.Length + 2 && token.Text[0] == '"'
                && span.StartLinePosition.Line == span.EndLinePosition.Line;
            if (!plain)
            {
                return $"#line {line} \"{path}\"";
            }

            // Columns are 1-based; skip the opening quote and stop before the closing one.
            var startColumn = span.StartLinePosition.Character + 2;
            var endColumn = span.EndLinePosition.Character;
            return $"#line ({line}, {startColumn}) - ({line}, {endColumn}) {ReturnPrefix.Length + 1} \"{path}\"";
        }

        private static HashSet<string> Identifiers(string expression) =>
            new(SyntaxFactory.ParseExpression(expression).DescendantNodesAndSelf()
                .OfType<IdentifierNameSyntax>().Select(i => i.Identifier.ValueText));

        private static string Identifier(string name) => name.Replace(".", "");

        private static string Escape(string name) =>
            SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

        private static string Order(AttributeData attribute)
        {
            var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation().GetLineSpan();
            return location is { } l ? $"{l.Path}:{l.StartLinePosition.Line:D8}:{l.StartLinePosition.Character:D8}" : "";
        }

        private static string TypeKey(INamedTypeSymbol type) =>
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat.WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted));

        private static string HintName(string typeKey)
        {
            var sb = new StringBuilder();
            foreach (var c in typeKey)
            {
                sb.Append(char.IsLetterOrDigit(c) || c == '.' ? c : '_');
            }

            return sb.Append(".Contracts.g.cs").ToString();
        }

        private static string Namespace(INamedTypeSymbol type) =>
            type.ContainingNamespace.IsGlobalNamespace ? "" : type.ContainingNamespace.ToDisplayString();

        private static int Depth(INamedTypeSymbol type)
        {
            var depth = 0;
            for (var t = type; t is not null; t = t.ContainingType)
            {
                depth++;
            }

            return depth;
        }

        private static string TypeOpen(INamedTypeSymbol type)
        {
            var chain = new List<INamedTypeSymbol>();
            for (var t = type; t is not null; t = t.ContainingType)
            {
                chain.Insert(0, t);
            }

            var sb = new StringBuilder();
            foreach (var t in chain)
            {
                var keyword = t.IsRecord ? "record" : t.TypeKind == TypeKind.Struct ? "struct" : t.TypeKind == TypeKind.Interface ? "interface" : "class";
                sb.Append("partial ").Append(keyword).Append(' ').Append(Escape(t.Name));
                if (t.TypeParameters.Length > 0)
                {
                    sb.Append('<').Append(string.Join(", ", t.TypeParameters.Select(p => Escape(p.Name)))).Append('>');
                }

                sb.AppendLine().AppendLine("{");
            }

            return sb.ToString();
        }
    }
}
