using DesignByContract;

namespace DesignByContract.Tests;

// Deliberately buggy classes that use expression contracts.

[Invariant("Count >= 0")]
public partial class ExpressionCounter
{
    public int Count { get; private set; }

    public bool IsOpen { get; set; } = true;

    [Requires("IsOpen")] // a single identifier that is not a method is an expression (here a property)
    [Requires("by > 0")]
    [Ensures("Count == old.Count + by")]
    public void Add(int by) => Count += by == 3 ? 4 : by; // bug when by == 3

    [Ensures("result == Count * 2")]
    public int Twice() => Count * 2 + (Count == 5 ? 1 : 0); // bug when Count == 5

    [Ensures("result.Length == text.Length")]
    public async Task<string> EchoAsync(string text)
    {
        await Task.Yield();
        return text == "bug" ? "oops!" : text;
    }

    public void Break() => Count = -1;

    [Requires("value >= 0")]
    public static int Root(int value) => (int)Math.Sqrt(value);

    // Two overloads with the same expression get separate compiled methods.
    [Requires("x != 0")]
    public int Divide(int x) => 100 / x;

    [Requires("x != 0")]
    public double Divide(double x) => 100 / x;

    public partial class Nested
    {
        [Requires("name.Length > 0")]
        public string Greet(string name) => "Hi " + name;
    }
}

[Invariant("Items.Count <= Capacity")]
public partial class Bag<T>
{
    public List<T> Items { get; } = new();

    public int Capacity { get; init; } = 2;

    [Requires("item is not null")]
    [Ensures("Items.Count == old.Items.Count || Items.Contains(item)")]
    public void Add(T item) => Items.Add(item);
}

public class ExpressionTests
{
    [Fact]
    public void Expression_preconditions_are_checked()
    {
        var c = new ExpressionCounter();
        c.Add(2);
        Assert.Equal("by > 0", Assert.Throws<PreconditionViolationException>(() => c.Add(0)).Contract);
        c.IsOpen = false;
        Assert.Equal("IsOpen", Assert.Throws<PreconditionViolationException>(() => c.Add(1)).Contract);
    }

    [Fact]
    public void Old_in_expression_detects_bug()
    {
        var ex = Assert.Throws<PostconditionViolationException>(() => new ExpressionCounter().Add(3));
        Assert.Equal("Count == old.Count + by", ex.Contract);
    }

    [Fact]
    public void Result_in_expression()
    {
        var c = new ExpressionCounter();
        c.Add(2);
        Assert.Equal(4, c.Twice());
        c.Add(1);
        c.Add(2);
        Assert.Throws<PostconditionViolationException>(() => c.Twice());
    }

    [Fact]
    public async Task Async_result_in_expression()
    {
        var c = new ExpressionCounter();
        Assert.Equal("hello", await c.EchoAsync("hello"));
        await Assert.ThrowsAsync<PostconditionViolationException>(() => c.EchoAsync("bug"));
    }

    [Fact]
    public void Class_level_invariant_expression()
    {
        var ex = Assert.Throws<InvariantViolationException>(() => new ExpressionCounter().Break());
        Assert.Equal("Count >= 0", ex.Contract);
    }

    [Fact]
    public void Static_method_and_overloads()
    {
        Assert.Equal(3, ExpressionCounter.Root(9));
        Assert.Throws<PreconditionViolationException>(() => ExpressionCounter.Root(-1));
        var c = new ExpressionCounter();
        Assert.Throws<PreconditionViolationException>(() => c.Divide(0));
        Assert.Throws<PreconditionViolationException>(() => c.Divide(0.0));
        Assert.Equal(50, c.Divide(2));
    }

    [Fact]
    public void Nested_partial_class()
    {
        Assert.Throws<PreconditionViolationException>(() => new ExpressionCounter.Nested().Greet(""));
    }

    [Fact]
    public void Generic_class_with_expressions()
    {
        var bag = new Bag<string>();
        bag.Add("a");
        bag.Add("b");
        Assert.Throws<PreconditionViolationException>(() => bag.Add(null!));
        Assert.Equal("Items.Count <= Capacity", Assert.Throws<InvariantViolationException>(() => bag.Add("c")).Contract);
    }
}
