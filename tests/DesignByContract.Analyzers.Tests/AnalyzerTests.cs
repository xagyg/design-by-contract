using System.Collections.Immutable;
using DesignByContract.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace DesignByContract.Analyzers.Tests;

public class AnalyzerTests
{
    private static async Task<string[]> Diagnose(string body)
    {
        var source = "using System.Threading.Tasks; using DesignByContract;\n" + body;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(p => MetadataReference.CreateFromFile(p))
            .Append(MetadataReference.CreateFromFile(typeof(RequiresAttribute).Assembly.Location));
        var compilation = CSharpCompilation.Create("Test", new[] { CSharpSyntaxTree.ParseText(source) }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var compileErrors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(compileErrors.Count == 0, string.Join("\n", compileErrors));
        var diagnostics = await compilation
            .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new ContractAnalyzer()))
            .GetAnalyzerDiagnosticsAsync();
        return diagnostics.Select(d => d.Id).OrderBy(id => id).ToArray();
    }

    [Fact]
    public async Task Valid_contracts_have_no_diagnostics()
    {
        var ids = await Diagnose("""
            public class Invoice
            {
                public decimal Total { get; private set; }

                [Requires(nameof(AmountPositive))]
                [Ensures(nameof(TotalIncreased))]
                public void Add(decimal amount) => Total += amount;

                [Ensures(nameof(ResultIsTotal))]
                public Task<decimal> GetTotalAsync() => Task.FromResult(Total);

                [Requires(nameof(Ok))]
                public Invoice(int seed) { }

                private static bool AmountPositive(decimal amount) => amount > 0;
                private bool TotalIncreased(decimal amount, Old<Invoice> old) => Total == old.Value.Total + amount;
                private bool ResultIsTotal(decimal result) => result == Total;
                private static bool Ok(int seed) => seed >= 0;

                [Invariant] private bool NonNegative() => Total >= 0;
            }
            """);
        Assert.Empty(ids);
    }

    [Fact]
    public async Task Nameof_of_a_non_method_is_DBC001()
    {
        var ids = await Diagnose("""
            public class C
            {
                public bool IsOpen => true;
                [Requires(nameof(IsOpen))] public void M() { }
            }
            """);
        Assert.Equal(new[] { "DBC001" }, ids);
    }

    [Fact]
    public async Task String_naming_a_method_suggests_nameof_DBC006()
    {
        var ids = await Diagnose("""
            public class C
            {
                [Requires("Check")] public void M() { }
                private bool Check() => true;
            }
            """);
        Assert.Equal(new[] { "DBC006" }, ids);
    }

    [Fact]
    public async Task Expression_on_non_partial_class_is_DBC010()
    {
        var ids = await Diagnose("""
            [Invariant("X >= 0")]
            public class C
            {
                public int X { get; set; }
                [Requires("x > 0")] public void M(int x) { }
            }
            """);
        Assert.Equal(new[] { "DBC010", "DBC010" }, ids);
    }

    [Fact]
    public async Task Expression_on_partial_class_is_fine()
    {
        var ids = await Diagnose("""
            [Invariant("X >= 0")]
            public partial class C
            {
                public int X { get; set; }
                [Requires("x > 0")] [Ensures("X == old.X")] public void M(int x) { }
            }
            """);
        Assert.Empty(ids);
    }

    [Fact]
    public async Task Expression_on_generic_method_is_DBC011()
    {
        var ids = await Diagnose("""
            public partial class C
            {
                [Requires("item != null")] public void M<T>(T item) { }
            }
            """);
        Assert.Equal(new[] { "DBC011" }, ids);
    }

    [Fact]
    public async Task Non_bool_contract_is_DBC002()
    {
        var ids = await Diagnose("""
            public class C
            {
                [Requires(nameof(Check))] public void M() { }
                private int Check() => 1;
            }
            """);
        Assert.Equal(new[] { "DBC002" }, ids);
    }

    [Theory]
    [InlineData("int amount")]          // wrong type
    [InlineData("decimal value")]       // wrong name
    [InlineData("decimal result")]      // result is only for postconditions
    public async Task Mismatched_parameter_is_DBC003(string parameter)
    {
        var ids = await Diagnose($$"""
            public class C
            {
                [Requires(nameof(Check))] public decimal M(decimal amount) => amount;
                private static bool Check({{parameter}}) => true;
            }
            """);
        Assert.Equal(new[] { "DBC003" }, ids);
    }

    [Fact]
    public async Task Result_on_void_method_is_DBC003()
    {
        var ids = await Diagnose("""
            public class C
            {
                [Ensures(nameof(Check))] public void M() { }
                private static bool Check(int result) => true;
            }
            """);
        Assert.Equal(new[] { "DBC003" }, ids);
    }

    [Theory]
    [InlineData("[Invariant] private bool Bad(int x) => true;")]
    [InlineData("[Invariant] private static bool Bad() => true;")]
    [InlineData("[Invariant] private int Bad() => 1;")]
    public async Task Bad_invariant_is_DBC004(string member)
    {
        var ids = await Diagnose($$"""public class C { {{member}} }""");
        Assert.Equal(new[] { "DBC004" }, ids);
    }

    [Fact]
    public async Task Instance_contract_on_static_method_is_DBC005()
    {
        var ids = await Diagnose("""
            public class C
            {
                [Requires(nameof(Check))] public static void M() { }
                private bool Check() => true;
            }
            """);
        Assert.Equal(new[] { "DBC005" }, ids);
    }

    [Fact]
    public async Task Overloaded_contract_is_DBC007()
    {
        var ids = await Diagnose("""
            public class C
            {
                [Requires(nameof(Check))] public void M(int x) { }
                private bool Check(int x) => true;
                private bool Check(string x) => true;
            }
            """);
        Assert.Equal(new[] { "DBC007" }, ids);
    }

    [Fact]
    public async Task Old_of_wrong_type_or_in_precondition_is_DBC008()
    {
        var ids = await Diagnose("""
            public class C
            {
                [Requires(nameof(Pre))] [Ensures(nameof(Post))] public void M() { }
                private bool Pre(Old<C> old) => true;
                private bool Post(Old<string> old) => true;
            }
            """);
        Assert.Equal(new[] { "DBC008", "DBC008" }, ids);
    }

    [Fact]
    public async Task Struct_is_DBC009()
    {
        var ids = await Diagnose("""
            public struct S
            {
                [Requires(nameof(Check))] public void M() { }
                private bool Check() => true;
            }
            """);
        Assert.Equal(new[] { "DBC009" }, ids);
    }

    [Fact]
    public async Task Interface_and_abstract_contracts_are_fine()
    {
        var ids = await Diagnose("""
            public interface IAccount
            {
                decimal Balance { get; }
                [Requires("amount > 0")] [Ensures("Balance == old.Balance + amount")] void Deposit(decimal amount);
                [Requires(nameof(CanWithdraw))] void Withdraw(decimal amount);
                bool CanWithdraw(decimal amount);
            }

            public abstract class Shape
            {
                [Ensures(nameof(Positive))] public abstract double Area();
                private static bool Positive(double result) => result > 0;
            }
            """);
        Assert.Empty(ids);
    }

    [Fact]
    public async Task Override_adding_precondition_to_contracted_member_is_DBC012()
    {
        var ids = await Diagnose("""
            public interface IAccount
            {
                [Requires("amount > 0")] void Deposit(decimal amount);
            }

            public class Account : IAccount
            {
                [Requires(nameof(Small))] public void Deposit(decimal amount) { }
                private static bool Small(decimal amount) => amount < 100;
            }

            public abstract class Base
            {
                [Ensures(nameof(Ok))] public abstract void Run(int x);
                private static bool Ok() => true;
            }

            public class Derived : Base
            {
                [Requires(nameof(Positive))] public override void Run(int x) { }
                private static bool Positive(int x) => x > 0;
            }
            """);
        Assert.Equal(new[] { "DBC012", "DBC012" }, ids);
    }

    [Fact]
    public async Task Precondition_on_override_of_uncontracted_member_is_DBC013_warning()
    {
        var ids = await Diagnose("""
            public class Thing : System.IComparable<Thing>
            {
                [Requires(nameof(NotNull))] public int CompareTo(Thing? other) => 0;
                private static bool NotNull(Thing? other) => other != null;
            }
            """);
        Assert.Equal(new[] { "DBC013" }, ids);
    }
}
