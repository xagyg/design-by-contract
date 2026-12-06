using Billing;
using DesignByContract;

namespace DesignByContract.Tests;

/// <summary>Implements an interface declared in the Billing assembly.</summary>
public class BuggyLedger : ILedger
{
    public decimal Total { get; private set; }

    public void Post(decimal amount) => Total += amount > 100 ? amount / 2 : amount; // bug over 100
}

/// <summary>Overrides a base class declared in the Billing assembly.</summary>
public class Discount : Fee
{
    public override decimal Compute(decimal amount) => -amount / 10; // bug: negative fee
}

public class CrossAssemblyTests
{
    [Fact]
    public void Interface_contracts_from_another_assembly_apply()
    {
        var ledger = new BuggyLedger();
        ledger.Post(10);
        Assert.Equal("amount != 0", Assert.Throws<PreconditionViolationException>(() => ledger.Post(0)).Contract);
        Assert.Equal("Total == old.Total + amount", Assert.Throws<PostconditionViolationException>(() => ledger.Post(500)).Contract);
    }

    [Fact]
    public void Base_class_contracts_from_another_assembly_apply()
    {
        var fee = new FlatFee();
        Assert.Equal(12.50m, fee.Apply(10));
        Assert.Throws<PreconditionViolationException>(() => fee.Apply(-1));

        var discount = new Discount();
        Assert.Throws<PreconditionViolationException>(() => discount.Compute(-1));
        Assert.Equal("result >= 0", Assert.Throws<PostconditionViolationException>(() => discount.Compute(10)).Contract);
    }
}
