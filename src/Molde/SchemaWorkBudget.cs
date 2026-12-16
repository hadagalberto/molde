namespace Molde;

internal sealed class SchemaWorkBudget
{
    private const int Maximum = 100_000;
    private int _used;

    public void Consume(string location)
    {
        if (++_used > Maximum)
        {
            throw new InvalidOperationException($"Schema evaluation work limit of {Maximum} operations exceeded at '{location}'.");
        }
    }
}
