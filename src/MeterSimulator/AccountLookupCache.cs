namespace GridPulse.MeterSimulator;

public sealed class AccountLookupCache
{
    private IReadOnlyDictionary<string, Guid>? _accountIdsByMeterId;

    public void Populate(IReadOnlyDictionary<string, Guid> accountIdsByMeterId)
    {
        _accountIdsByMeterId = accountIdsByMeterId;
    }

    public Guid GetAccountId(string meterId) => _accountIdsByMeterId![meterId];

    /// <summary>Returns true when no accounts have been populated. Used by the worker to skip reading production in smoke-test mode.</summary>
    public bool IsEmpty => _accountIdsByMeterId is null;
}
