using DesignByContract;

namespace Billing;

/// <summary>
/// Written with expression contracts (Invoice uses named contract methods instead). The class is
/// partial so each expression can be compiled into a hidden method: a typo or type error in an
/// expression is a normal compile error, reported on the attribute.
/// </summary>
[Invariant("Balance >= -OverdraftLimit")]
public partial class BankAccount
{
    [Requires("overdraftLimit >= 0")]
    public BankAccount(decimal overdraftLimit) => OverdraftLimit = overdraftLimit;

    public decimal Balance { get; protected set; }

    public decimal OverdraftLimit { get; }

    /// <summary>
    /// Callers check this before withdrawing; it is also the precondition of <see cref="Withdraw"/>.
    /// Insufficient funds is a business situation the caller handles; calling Withdraw anyway is a bug.
    /// </summary>
    public bool CanWithdraw(decimal amount) => Balance - amount >= -OverdraftLimit;

    [Requires("amount > 0")]
    [Ensures("Balance == old.Balance + amount")]
    public void Deposit(decimal amount) => Balance += amount;

    [Requires("amount > 0")]
    [Requires(nameof(CanWithdraw))] // a method name and an expression can be mixed
    [Ensures("Balance == old.Balance - amount")]
    public void Withdraw(decimal amount) => Balance -= amount;

    [Requires("amount > 0")]
    [Requires("to != null && to != this")]
    [Requires(nameof(CanWithdraw))]
    [Ensures("Balance == old.Balance - amount")]
    public void Transfer(BankAccount to, decimal amount)
    {
        Withdraw(amount); // a call on itself: invariants are not re-checked mid-operation
        to.Deposit(amount);
    }

    [Ensures("result == Balance")]
    public async Task<decimal> GetBalanceAsync()
    {
        await Task.Yield();
        return Balance;
    }
}

/// <summary>Inherits BankAccount's invariant and adds its own.</summary>
[Invariant("InterestRate >= 0 && InterestRate < 1")]
public partial class SavingsAccount : BankAccount
{
    public SavingsAccount(decimal interestRate) : base(0) => InterestRate = interestRate;

    public decimal InterestRate { get; set; }

    [Ensures("Balance == old.Balance + Math.Round(old.Balance * InterestRate, 2)")]
    public void ApplyInterest() => Balance += Math.Round(Balance * InterestRate, 2);
}
