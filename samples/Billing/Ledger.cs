using DesignByContract;

namespace Billing;

/// <summary>
/// An interface with contracts: every class implementing it, in this assembly or another,
/// gets these checks woven in.
/// </summary>
public interface ILedger
{
    decimal Total { get; }

    [Requires("amount != 0")]
    [Ensures("Total == old.Total + amount")]
    void Post(decimal amount);
}

/// <summary>A base class whose contracts are inherited by overrides, here or in other assemblies.</summary>
public abstract partial class Fee
{
    [Requires("amount >= 0")]
    [Ensures("result >= 0")]
    public abstract decimal Compute(decimal amount);

    [Requires("amount >= 0")]
    [Ensures("result >= amount")]
    public virtual decimal Apply(decimal amount) => amount + Compute(amount);
}

public sealed class FlatFee : Fee
{
    public override decimal Compute(decimal amount) => 2.50m;
}
