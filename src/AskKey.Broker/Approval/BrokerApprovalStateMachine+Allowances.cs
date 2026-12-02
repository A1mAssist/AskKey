namespace AskKey.Broker.Approval;

public sealed record BrokerTimedAllowance(string? Group, IReadOnlyList<string> CredentialIds, DateTimeOffset ExpiresAt);

public sealed partial class BrokerApprovalStateMachine
{
    public void UpdateDefaultTimedAllowance(TimeSpan duration)
    {
        Mutate(() => _defaultTimedAllowance = ValidDuration(duration) ? duration : TimeSpan.FromMinutes(30));
    }

    /// <summary>App-only projection; the public Broker RPC surface does not expose it.</summary>
    public DateTimeOffset? TimedAllowanceDeadline(string credentialId)
        => Mutate<DateTimeOffset?>(() =>
        {
            ExpireTimedAllowancesLocked(_clock());
            return _timedAllowances.TryGetValue(credentialId, out var allowance) ? allowance.ExpiresAt : null;
        });

    public IReadOnlyList<BrokerTimedAllowance> ActiveTimedAllowances()
        => Mutate(() =>
        {
            ExpireTimedAllowancesLocked(_clock());
            return (IReadOnlyList<BrokerTimedAllowance>)_timedAllowances.GroupBy(pair => pair.Value)
                .Select(group => new BrokerTimedAllowance(group.Key.Group,
                    Array.AsReadOnly(group.Select(pair => pair.Key).ToArray()), group.Key.ExpiresAt))
                .OrderBy(allowance => allowance.ExpiresAt).ToArray();
        });

    public bool RevokeTimedAllowance(string credentialId)
    {
        var result = Mutate(() =>
        {
            var ids = _timedAllowances.TryGetValue(credentialId, out var allowance)
                ? _timedAllowances.Where(pair => ReferenceEquals(pair.Value, allowance)).Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in ids)
            {
                _timedAllowances.Remove(id);
                InvalidateRuntimeAuthorizationsLocked(id);
            }
            foreach (var operationId in _entriesByOperationId.Keys.ToArray())
            {
                var entry = _entriesByOperationId[operationId];
                if (!ids.Contains(entry.Request.CredentialId)) continue;
                if (entry.State != BrokerRequestState.Approved) continue;
                if (entry.Committing) continue;
                if (!entry.ApprovedByTimedAllowance) continue;
                entry.State = BrokerRequestState.Cancelled;
            }
            return (Ids: ids, Handler: _timedAllowanceRevoked);
        });
        foreach (var id in result.Ids) result.Handler(id);
        return result.Ids.Count > 0;
    }

    public void RevokeAllTimedAllowances()
    {
        var result = Mutate(() =>
        {
            var credentialIds = _timedAllowances.Keys.ToArray();
            _allowanceRevocationVersion++;
            _timedAllowances.Clear();
            InvalidateRuntimeAuthorizationsLocked();
            foreach (var operationId in _entriesByOperationId.Keys.ToArray())
            {
                var entry = _entriesByOperationId[operationId];
                if (entry.State != BrokerRequestState.Approved) continue;
                if (entry.Committing) continue;
                if (!entry.ApprovedByTimedAllowance) continue;
                entry.State = BrokerRequestState.Cancelled;
            }
            return (CredentialIds: credentialIds, Handler: _timedAllowanceRevoked);
        });
        foreach (var credentialId in result.CredentialIds) result.Handler(credentialId);
    }

    public void SetTimedAllowanceRevokedHandler(Action<string> handler)
    {
        Mutate(() => _timedAllowanceRevoked = handler);
    }
}
