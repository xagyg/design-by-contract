using Billing;
using DesignByContract;

namespace DesignByContract.Tests;

[CollectionDefinition("RuntimeLevel", DisableParallelization = true)]
public class RuntimeLevelCollection
{
}

public partial class LevelFlipper
{
    public int Value { get; private set; }

    /// <summary>Turns checking back on half way through: the postcondition must still be skipped.</summary>
    [Ensures("Value == old.Value + 1")]
    public void BumpAndEnableChecks()
    {
        ContractSettings.Level = ContractLevel.All;
        Value += 5;
    }
}

/// <summary>
/// The runtime level is process-wide, so these tests run on their own, and restore it afterwards.
/// </summary>
[Collection("RuntimeLevel")]
public sealed class RuntimeLevelTests : IDisposable
{
    public void Dispose() => ContractSettings.Level = ContractLevel.All;

    [Fact]
    public void Default_runtime_level_is_All_so_the_build_level_applies()
    {
        Assert.Equal(ContractLevel.All, ContractSettings.Level);
        Assert.Throws<PreconditionViolationException>(() => new Invoice().AddLine("x", -1));
    }

    [Fact]
    public void None_turns_every_woven_check_off()
    {
        ContractSettings.Level = ContractLevel.None;
        var invoice = new Invoice();
        invoice.AddLine("refund", -5m);            // precondition off
        new BuggyCounter().Increment();            // postcondition off
        new Thermostat().SetTarget(99);            // invariant off
        Assert.Equal(-5m, invoice.Total);
    }

    [Fact]
    public void Preconditions_level_skips_postconditions_and_invariants()
    {
        ContractSettings.Level = ContractLevel.Preconditions;
        Assert.Throws<PreconditionViolationException>(() => new Invoice().AddLine("x", 0));
        new BuggyCounter().Increment();
        new Thermostat().SetTarget(99);
    }

    [Fact]
    public void PreAndPost_level_skips_invariants_only()
    {
        ContractSettings.Level = ContractLevel.PreAndPost;
        Assert.Throws<PostconditionViolationException>(() => new BuggyCounter().Increment());
        new Thermostat().SetTarget(99);
    }

    [Fact]
    public async Task Async_postconditions_follow_the_level()
    {
        ContractSettings.Level = ContractLevel.Preconditions;
        Assert.Equal(7, await new BuggyCounter().DoubleAsync(3));
        ContractSettings.Level = ContractLevel.All;
        await Assert.ThrowsAsync<PostconditionViolationException>(() => new BuggyCounter().DoubleAsync(3));
    }

    [Fact]
    public void Postconditions_decided_on_entry_skip_the_old_snapshot()
    {
        ContractSettings.Level = ContractLevel.Preconditions;
        var flipper = new LevelFlipper();
        flipper.BumpAndEnableChecks(); // no snapshot was taken, so the postcondition must not run
        Assert.Equal(5, flipper.Value);
        Assert.Throws<PostconditionViolationException>(() => flipper.BumpAndEnableChecks());
    }

    [Fact]
    public void Configure_reads_any_configuration_source()
    {
        var settings = new Dictionary<string, string?> { ["DesignByContract:Level"] = "preconditions" };
        ContractSettings.Configure(key => settings.TryGetValue(key, out var v) ? v : null);
        Assert.Equal(ContractLevel.Preconditions, ContractSettings.Level);

        ContractSettings.Configure(_ => null); // missing setting: unchanged
        Assert.Equal(ContractLevel.Preconditions, ContractSettings.Level);

        Assert.Throws<FormatException>(() => ContractSettings.Configure(_ => "Sometimes"));
    }

    [Fact]
    public void The_runtime_level_cannot_raise_the_build_level()
    {
        ContractSettings.Level = ContractLevel.All;
        var sample = new LevelSamples.PreconditionsOnly(); // built with ContractLevel=Preconditions
        sample.Run(1);
        Assert.Equal(-100, sample.State);
    }
}

public class ExceptionPropertyTests
{
    [Fact]
    public void Exception_exposes_kind_type_method_and_contract()
    {
        var ex = Assert.Throws<PreconditionViolationException>(() => new BankAccount(0).Deposit(0));
        Assert.Equal(ContractKind.Precondition, ex.Kind);
        Assert.Equal("Billing.BankAccount", ex.TypeName);
        Assert.Equal("Deposit", ex.MethodName);
        Assert.Equal("BankAccount.Deposit(Decimal)", ex.Member);
        Assert.Equal("amount > 0", ex.Contract);
    }

    [Fact]
    public void Invariant_exception_properties()
    {
        var ex = Assert.Throws<InvariantViolationException>(() => new Thermostat().SetTarget(99));
        Assert.Equal(ContractKind.Invariant, ex.Kind);
        Assert.Equal("DesignByContract.Tests.Thermostat", ex.TypeName);
        Assert.Equal("SetTarget", ex.MethodName);
        Assert.Equal("Thermostat.SetTarget(Int32) on exit", ex.Member);
        Assert.Equal("InRange", ex.Contract);
    }

    [Fact]
    public void Constructor_method_name()
    {
        var ex = Assert.Throws<PreconditionViolationException>(() => new BankAccount(-1));
        Assert.Equal(".ctor", ex.MethodName);
    }
}
