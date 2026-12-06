using DesignByContract;

namespace DesignByContract.Tests;

// ---------------------------------------------------------------- interfaces

public interface IWallet
{
    decimal Balance { get; }

    [Requires("amount > 0")]
    [Ensures("Balance == old.Balance + amount")]
    void Deposit(decimal amount);

    [Requires(nameof(CanSpend))] // a named contract that is itself an interface member
    [Ensures("result == Balance")]
    decimal Spend(decimal amount);

    bool CanSpend(decimal amount);
}

/// <summary>Implicit implementation, with renamed parameters and a bug in Deposit.</summary>
public class Wallet : IWallet
{
    public decimal Balance { get; private set; }

    public void Deposit(decimal value) => Balance += value == 7 ? 8 : value; // bug when 7

    public decimal Spend(decimal howMuch)
    {
        Balance -= howMuch;
        return Balance;
    }

    public bool CanSpend(decimal amount) => amount <= Balance;
}

/// <summary>Explicit implementation.</summary>
public class HiddenWallet : IWallet
{
    private decimal balance;

    decimal IWallet.Balance => balance;

    void IWallet.Deposit(decimal amount) => balance += amount;

    decimal IWallet.Spend(decimal amount) => balance -= amount;

    bool IWallet.CanSpend(decimal amount) => amount <= balance;
}

public interface IStore<T>
{
    int Count { get; }

    [Requires("item != null")]
    [Ensures("Count == old.Count + 1")]
    void Add(T item);
}

public class Store<T> : IStore<T>
{
    private readonly List<T> items = new();

    public int Count { get; private set; }

    public void Add(T item)
    {
        items.Add(item);
        Count = items.Count;
    }
}

public class StringStore : IStore<string>
{
    public int Count { get; private set; }

    public void Add(string item) => Count += item == "twice" ? 2 : 1; // bug
}

// ---------------------------------------------------------------- base classes

public abstract partial class Shape
{
    [Ensures("result > 0")]
    public abstract double Area();

    [Requires("factor > 0")]
    [Ensures(nameof(Grew))]
    public virtual void Scale(double factor) { }

    private bool Grew(double factor, Old<Shape> old) => factor < 1 || Area() >= old.Value.Area();
}

public class Square : Shape
{
    public double Side { get; private set; } = 1;

    public override double Area() => Side == 0 ? 0 : Side * Side;

    // Adds a postcondition: combined with the inherited ones.
    [Ensures(nameof(SideIsScaled))]
    public override void Scale(double factor) => Side = Side * factor == 9 ? 0 : Side * factor;

    public void Collapse() => Side = 0;

    private bool SideIsScaled(double factor, Old<Square> old) => Side == old.Value.Side * factor || Side == 0;
}

public class TinySquare : Square
{
    public override void Scale(double factor) => base.Scale(factor);
}

public class InheritanceTests
{
    [Fact]
    public void Interface_precondition_applies_to_implementation()
    {
        IWallet wallet = new Wallet();
        var ex = Assert.Throws<PreconditionViolationException>(() => wallet.Deposit(-1));
        Assert.Equal("amount > 0", ex.Contract);
        Assert.Contains("Wallet.Deposit", ex.Member);
    }

    [Fact]
    public void Interface_contract_applies_when_called_through_the_class()
    {
        var wallet = new Wallet();
        Assert.Throws<PreconditionViolationException>(() => wallet.Deposit(0));
    }

    [Fact]
    public void Interface_postcondition_with_old_and_renamed_parameter()
    {
        var wallet = new Wallet();
        wallet.Deposit(5);
        var ex = Assert.Throws<PostconditionViolationException>(() => wallet.Deposit(7));
        Assert.Equal("Balance == old.Balance + amount", ex.Contract);
    }

    [Fact]
    public void Interface_named_contract_and_result()
    {
        var wallet = new Wallet();
        wallet.Deposit(10);
        Assert.Equal(4, wallet.Spend(6));
        var ex = Assert.Throws<PreconditionViolationException>(() => wallet.Spend(100));
        Assert.Equal("CanSpend", ex.Contract);
    }

    [Fact]
    public void Explicit_implementation_is_checked()
    {
        IWallet wallet = new HiddenWallet();
        wallet.Deposit(3);
        Assert.Throws<PreconditionViolationException>(() => wallet.Deposit(0));
        Assert.Throws<PreconditionViolationException>(() => wallet.Spend(10));
    }

    [Fact]
    public void Generic_interface_on_generic_and_closed_classes()
    {
        var store = new Store<string>();
        store.Add("a");
        Assert.Throws<PreconditionViolationException>(() => store.Add(null!));

        var strings = new StringStore();
        strings.Add("a");
        Assert.Throws<PostconditionViolationException>(() => strings.Add("twice"));
        Assert.Throws<PreconditionViolationException>(() => strings.Add(null!));
    }

    [Fact]
    public void Abstract_postcondition_applies_to_override()
    {
        var square = new Square();
        Assert.Equal(1, square.Area());
        square.Collapse();
        var ex = Assert.Throws<PostconditionViolationException>(() => square.Area());
        Assert.Equal("result > 0", ex.Contract);
    }

    [Fact]
    public void Virtual_contracts_are_inherited_and_added_postconditions_are_combined()
    {
        var square = new Square();
        square.Scale(2);
        Assert.Equal("factor > 0", Assert.Throws<PreconditionViolationException>(() => square.Scale(-1)).Contract);

        // Side 2 * 4.5 == 9 hits the bug: Side becomes 0, so the inherited Grew postcondition fails.
        Assert.Equal("Grew", Assert.Throws<PostconditionViolationException>(() => square.Scale(4.5)).Contract);
    }

    [Fact]
    public void Contracts_are_inherited_through_several_levels()
    {
        var tiny = new TinySquare();
        Assert.Throws<PreconditionViolationException>(() => tiny.Scale(0));
    }
}
