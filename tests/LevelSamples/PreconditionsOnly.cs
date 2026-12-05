using DesignByContract;

namespace LevelSamples;

public class PreconditionsOnly
{
    public int State { get; private set; }

    [Requires(nameof(Positive))]
    [Ensures(nameof(NeverTrue))]
    public void Run(int x) => State = -100;

    private static bool Positive(int x) => x > 0;

    private static bool NeverTrue() => false;

    [Invariant]
    private bool StateNonNegative() => State >= 0;
}
