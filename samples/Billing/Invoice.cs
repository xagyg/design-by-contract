using DesignByContract;

namespace Billing;

public sealed record InvoiceLine(string Description, decimal Amount);

/// <summary>
/// Contracts state what must be true for the code to be correct. They are not business rules:
/// "a customer may not be invoiced over their credit limit" is ordinary code that returns an error.
/// </summary>
public class Invoice
{
    private readonly List<InvoiceLine> lines = new();

    public decimal Total { get; private set; }

    public int LineCount { get; private set; }

    public bool IsIssued { get; private set; }

    public IReadOnlyList<InvoiceLine> Lines => lines;

    [Requires(nameof(DescriptionGiven))]
    [Requires(nameof(AmountPositive))]
    [Requires(nameof(IsDraft))]
    [Ensures(nameof(TotalIncreasedByAmount))]
    [Ensures(nameof(OneMoreLine))]
    public void AddLine(string description, decimal amount)
    {
        lines.Add(new InvoiceLine(description, amount));
        LineCount++;
        Total += amount;
    }

    [Requires(nameof(HasLines))]
    [Requires(nameof(IsDraft))]
    [Ensures(nameof(IsNowIssued))]
    public void Issue() => IsIssued = true;

    // ---- preconditions
    private static bool DescriptionGiven(string description) => !string.IsNullOrWhiteSpace(description);

    private static bool AmountPositive(decimal amount) => amount > 0;

    private bool IsDraft() => !IsIssued;

    private bool HasLines() => LineCount > 0;

    // ---- postconditions
    private bool TotalIncreasedByAmount(decimal amount, Old<Invoice> old) => Total == old.Value.Total + amount;

    private bool OneMoreLine(Old<Invoice> old) => LineCount == old.Value.LineCount + 1;

    private bool IsNowIssued() => IsIssued;

    // ---- invariants: never called by you, checked by the weaver
    [Invariant]
    private bool TotalIsSumOfLines() => Total == lines.Sum(l => l.Amount);

    [Invariant]
    private bool LineCountMatches() => LineCount == lines.Count;
}
