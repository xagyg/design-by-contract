using Billing;
using DesignByContract;

namespace DesignByContract.Tests;

public class InvoiceTests
{
    [Fact]
    public void Valid_use_passes_every_contract()
    {
        var invoice = new Invoice();
        invoice.AddLine("Consulting", 100m);
        invoice.AddLine("Travel", 25.50m);
        invoice.Issue();

        Assert.Equal(125.50m, invoice.Total);
        Assert.True(invoice.IsIssued);
    }

    [Fact]
    public void Non_positive_amount_breaks_a_precondition()
    {
        var invoice = new Invoice();
        var ex = Assert.Throws<PreconditionViolationException>(() => invoice.AddLine("Refund", -5m));
        Assert.Equal("AmountPositive", ex.Contract);
        Assert.Contains("Invoice.AddLine", ex.Member);
        Assert.Equal(0, invoice.LineCount);
    }

    [Fact]
    public void Blank_description_breaks_a_precondition()
    {
        var ex = Assert.Throws<PreconditionViolationException>(() => new Invoice().AddLine(" ", 5m));
        Assert.Equal("DescriptionGiven", ex.Contract);
    }

    [Fact]
    public void Issuing_an_empty_invoice_breaks_a_precondition()
    {
        var ex = Assert.Throws<PreconditionViolationException>(() => new Invoice().Issue());
        Assert.Equal("HasLines", ex.Contract);
    }

    [Fact]
    public void Adding_to_an_issued_invoice_breaks_a_precondition()
    {
        var invoice = new Invoice();
        invoice.AddLine("Consulting", 100m);
        invoice.Issue();
        var ex = Assert.Throws<PreconditionViolationException>(() => invoice.AddLine("More", 1m));
        Assert.Equal("IsDraft", ex.Contract);
    }
}

public class BankAccountTests
{
    [Fact]
    public void Deposit_and_withdraw_within_limit()
    {
        var account = new BankAccount(overdraftLimit: 50m);
        account.Deposit(100m);
        account.Withdraw(140m);
        Assert.Equal(-40m, account.Balance);
    }

    [Fact]
    public void Withdrawing_past_the_limit_is_a_caller_bug()
    {
        var account = new BankAccount(0m);
        account.Deposit(10m);
        Assert.False(account.CanWithdraw(20m)); // the business check the caller should make
        var ex = Assert.Throws<PreconditionViolationException>(() => account.Withdraw(20m));
        Assert.Equal("CanWithdraw", ex.Contract);
        Assert.Equal(10m, account.Balance);
    }

    [Fact]
    public void Expression_precondition_reports_the_expression()
    {
        var account = new BankAccount(0m);
        var ex = Assert.Throws<PreconditionViolationException>(() => account.Deposit(0m));
        Assert.Equal("amount > 0", ex.Contract);
        Assert.Contains("Precondition 'amount > 0' failed in BankAccount.Deposit", ex.Message);
    }

    [Fact]
    public void Transfer_to_itself_breaks_an_expression_precondition()
    {
        var account = new BankAccount(0m);
        account.Deposit(10m);
        var ex = Assert.Throws<PreconditionViolationException>(() => account.Transfer(account, 5m));
        Assert.Equal("to != null && to != this", ex.Contract);
    }

    [Fact]
    public void Constructor_precondition_is_checked()
    {
        var ex = Assert.Throws<PreconditionViolationException>(() => new BankAccount(-1m));
        Assert.Equal("overdraftLimit >= 0", ex.Contract);
    }

    [Fact]
    public void Transfer_calls_its_own_public_methods_without_tripping_contracts()
    {
        var from = new BankAccount(0m);
        var to = new BankAccount(0m);
        from.Deposit(30m);
        from.Transfer(to, 30m);
        Assert.Equal(0m, from.Balance);
        Assert.Equal(30m, to.Balance);
    }

    [Fact]
    public async Task Async_postcondition_is_checked_after_completion()
    {
        var account = new BankAccount(0m);
        account.Deposit(12m);
        Assert.Equal(12m, await account.GetBalanceAsync());
    }

    [Fact]
    public void Derived_class_checks_inherited_and_own_invariants()
    {
        var savings = new SavingsAccount(0.10m);
        savings.Deposit(100m);
        savings.ApplyInterest();
        Assert.Equal(110m, savings.Balance);

        var ex = Assert.Throws<InvariantViolationException>(() => savings.InterestRate = 2m);
        Assert.Equal("InterestRate >= 0 && InterestRate < 1", ex.Contract);
        Assert.Contains("on exit", ex.Member);
    }

    [Fact]
    public void Constructor_establishes_invariant()
    {
        var ex = Assert.Throws<InvariantViolationException>(() => new SavingsAccount(-0.5m));
        Assert.Equal("InterestRate >= 0 && InterestRate < 1", ex.Contract);
    }
}
