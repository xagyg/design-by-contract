using DesignByContract.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace DesignByContract.Analyzers.Tests;

public class GeneratorTests
{
    private static (Compilation output, Diagnostic[] errors, string generated) Run(string source)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(p => MetadataReference.CreateFromFile(p))
            .Append(MetadataReference.CreateFromFile(typeof(RequiresAttribute).Assembly.Location));
        var tree = CSharpSyntaxTree.ParseText("using System; using DesignByContract;\n" + source, path: "/src/Account.cs");
        var compilation = CSharpCompilation.Create("Test", new[] { tree }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        CSharpGeneratorDriver.Create(new ContractExpressionGenerator())
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        var generated = string.Join("\n", output.SyntaxTrees.Skip(1).Select(t => t.ToString()));
        var errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        return (output, errors, generated);
    }

    [Fact]
    public void Generates_compiler_checked_methods()
    {
        var (_, errors, generated) = Run("""
            namespace Bank
            {
                [Invariant("Balance >= 0")]
                public partial class Account
                {
                    public decimal Balance { get; private set; }

                    [Requires("amount > 0")]
                    [Ensures("Balance == old.Balance + amount")]
                    public void Deposit(decimal amount) => Balance += amount;

                    [Ensures("result == Balance")]
                    public decimal Get() => Balance;
                }
            }
            """);
        Assert.Empty(errors);
        Assert.Contains("partial class Account", generated);
        Assert.Contains("GeneratedContract(global::DesignByContract.ContractKind.Precondition, \"Deposit\", \"amount > 0\")", generated);
        Assert.Contains("private bool __Dbc_Ensures_Deposit_", generated);
        Assert.Contains("global::DesignByContract.Old<global::Bank.Account> __old", generated);
        Assert.Contains("decimal result", generated);
        Assert.Contains("[global::DesignByContract.Invariant]", generated);
    }

    [Fact]
    public void Error_in_expression_is_reported_on_the_attribute()
    {
        var (_, errors, _) = Run("""
            public partial class Account
            {
                public decimal Balance { get; private set; }

                [Requires("amount > Balanse")]
                public void Deposit(decimal amount) => Balance += amount;
            }
            """);
        var error = Assert.Single(errors);
        Assert.Equal("CS0103", error.Id); // the name 'Balanse' does not exist
        var span = error.Location.GetMappedLineSpan();
        Assert.Equal("/src/Account.cs", span.Path);
        // Line 6 of the file (with the using line prepended), at the word Balanse inside the string.
        Assert.Equal(5, span.StartLinePosition.Line);
        Assert.Equal("    [Requires(\"amount > ".Length, span.StartLinePosition.Character);
    }

    [Fact]
    public void Method_names_and_non_partial_classes_generate_nothing()
    {
        var (_, errors, generated) = Run("""
            public partial class A
            {
                [Requires(nameof(Ok))] public void M() { }
                [Requires("Ok")] public void N() { }
                private bool Ok() => true;
            }

            public class B
            {
                [Requires("x > 0")] public void M(int x) { }
            }
            """);
        Assert.Empty(errors);
        Assert.Equal("", generated);
    }

    [Fact]
    public void Interface_expressions_go_to_a_helper_class_through_self()
    {
        var (_, errors, generated) = Run("""
            namespace Bank
            {
                public interface IAccount
                {
                    decimal Balance { get; }
                    [Requires("amount > 0 && this != null")]
                    [Ensures("Balance == old.Balance + amount")]
                    void Deposit(decimal amount);
                }
            }
            """);
        Assert.Empty(errors);
        Assert.Contains("public static class IAccount__DbcContracts", generated);
        Assert.Contains("(global::Bank.IAccount __self, decimal amount)", generated);
        Assert.Contains("return (amount > 0 && __self != null);", generated);
        Assert.Contains("return (__self.Balance == old.Balance + amount);", generated);
    }

    [Fact]
    public void Error_in_interface_expression_is_reported_on_the_attribute_line()
    {
        var (_, errors, _) = Run("""
            public interface IAccount
            {
                [Requires("amount > Nope")]
                void Deposit(decimal amount);
            }
            """);
        var error = Assert.Single(errors);
        Assert.Equal("CS0103", error.Id);
        Assert.Equal(3, error.Location.GetMappedLineSpan().StartLinePosition.Line);
    }
}
