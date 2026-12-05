using DesignByContract;

namespace DesignByContract.Tests;

// Deliberately buggy classes that exercise each kind of check.

public class BuggyCounter
{
    public int Value { get; private set; }

    [Ensures(nameof(IncrementedByOne))]
    public void Increment() => Value += 2; // bug

    [Ensures(nameof(ResultIsDouble))]
    public int Double(int x) => x * 2 + (x == 3 ? 1 : 0); // bug when x == 3

    [Ensures(nameof(ArgumentsAreAsPassed))]
    public int Consume(int x)
    {
        x = 0; // postconditions see the value that was passed in
        return x;
    }

    [Ensures(nameof(ResultIsDouble))]
    public async Task<int> DoubleAsync(int x)
    {
        await Task.Yield();
        return x == 3 ? 7 : x * 2;
    }

    [Requires(nameof(Positive))]
    public async Task<int> NeedsPositiveAsync(int x)
    {
        await Task.Yield();
        return x;
    }

    [Ensures(nameof(IncrementedByOne))]
    public void ThrowsBeforeFinishing()
    {
        Value += 5;
        throw new InvalidOperationException("boom");
    }

    private static bool Positive(int x) => x > 0;

    private bool IncrementedByOne(Old<BuggyCounter> old) => Value == old.Value.Value + 1;

    private static bool ResultIsDouble(int x, int result) => result == x * 2;

    private static bool ArgumentsAreAsPassed(int x, int result) => result == x; // fails: x is 5 as passed, result is 0
}

public class Thermostat
{
    public int Target { get; private set; } = 20;

    public void SetTarget(int value) => Target = value;

    public void Nudge()
    {
        Target = 1000;   // temporarily broken...
        SetTarget(21);   // ...self-call does not check invariants mid-operation
    }

    public void BreakThenThrow()
    {
        Target = 1000;
        throw new InvalidOperationException("failed half way");
    }

    public void Repair() => Target = 20;

    [SkipInvariant]
    public void Calibrate() => Target = 500;

    [Invariant]
    private bool InRange() => Target is >= 5 and <= 30;
}

public class Box<T>
    where T : class
{
    public T? Item { get; private set; }

    [Requires(nameof(NotNull))]
    [Ensures(nameof(Stored))]
    public void Put(T item) => Item = item;

    private static bool NotNull(T item) => item is not null;

    private bool Stored(T item) => ReferenceEquals(Item, item);

    [Invariant]
    private bool Ok() => true;
}

public class Reentrant
{
    public int Calls { get; private set; }

    [Requires(nameof(Check))]
    public void Run() { }

    public bool Check()
    {
        Calls++;
        return true;
    }

    [Invariant]
    private bool UsesPublicMethod() => Check();
}

public class WeavingTests
{
    [Fact]
    public void Postcondition_with_old_value_detects_bug()
    {
        var ex = Assert.Throws<PostconditionViolationException>(() => new BuggyCounter().Increment());
        Assert.Equal("IncrementedByOne", ex.Contract);
        Assert.Equal(ContractKind.Postcondition, ex.Kind);
    }

    [Fact]
    public void Postcondition_sees_result()
    {
        var counter = new BuggyCounter();
        Assert.Equal(4, counter.Double(2));
        Assert.Throws<PostconditionViolationException>(() => counter.Double(3));
    }

    [Fact]
    public void Postcondition_sees_parameter_values_as_passed()
    {
        Assert.Throws<PostconditionViolationException>(() => new BuggyCounter().Consume(5));
    }

    [Fact]
    public async Task Async_postcondition_fails_when_the_task_completes()
    {
        var counter = new BuggyCounter();
        Assert.Equal(4, await counter.DoubleAsync(2));
        var task = counter.DoubleAsync(3);
        await Assert.ThrowsAsync<PostconditionViolationException>(() => task);
    }

    [Fact]
    public void Async_precondition_throws_synchronously()
    {
        Assert.Throws<PreconditionViolationException>(() => { _ = new BuggyCounter().NeedsPositiveAsync(-1); });
    }

    [Fact]
    public void Postcondition_is_skipped_when_method_throws()
    {
        Assert.Throws<InvalidOperationException>(() => new BuggyCounter().ThrowsBeforeFinishing());
    }

    [Fact]
    public void Invariant_checked_on_exit_of_public_method()
    {
        var t = new Thermostat();
        var ex = Assert.Throws<InvariantViolationException>(() => t.SetTarget(99));
        Assert.Equal("InRange", ex.Contract);
    }

    [Fact]
    public void Self_calls_do_not_check_invariants_mid_operation()
    {
        var t = new Thermostat();
        t.Nudge();
        Assert.Equal(21, t.Target);
    }

    [Fact]
    public void Exit_invariant_skipped_on_exception_but_entry_catches_broken_state()
    {
        var t = new Thermostat();
        Assert.Throws<InvalidOperationException>(() => t.BreakThenThrow());
        var ex = Assert.Throws<InvariantViolationException>(() => t.Repair());
        Assert.Contains("on entry", ex.Member);
    }

    [Fact]
    public void SkipInvariant_opts_out()
    {
        var t = new Thermostat();
        t.Calibrate();
        Assert.Equal(500, t.Target);
    }

    [Fact]
    public void Getters_are_not_checked()
    {
        var t = new Thermostat();
        t.Calibrate();
        Assert.Equal(500, t.Target);
    }

    [Fact]
    public void Generic_types_are_supported()
    {
        var box = new Box<string>();
        box.Put("x");
        Assert.Equal("x", box.Item);
        Assert.Throws<PreconditionViolationException>(() => box.Put(null!));
    }

    [Fact]
    public void Contracts_are_not_checked_while_a_contract_runs()
    {
        var r = new Reentrant();
        r.Run();
        Assert.True(r.Calls > 0);
    }
}

public class LevelTests
{
    [Fact]
    public void Preconditions_level_checks_only_preconditions()
    {
        var sample = new LevelSamples.PreconditionsOnly();
        Assert.Throws<PreconditionViolationException>(() => sample.Run(-1));
        sample.Run(1); // its broken postcondition and invariant are not woven
        Assert.Equal(-100, sample.State);
    }
}
