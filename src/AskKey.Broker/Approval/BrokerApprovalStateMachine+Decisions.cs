namespace AskKey.Broker.Approval;

public sealed partial class BrokerApprovalStateMachine
{
    public BrokerApprovalTicket Decide(
        string requestId,
        string capability,
        BrokerApprovalDecision decision)
        => Decide(requestId, capability, decision, _clock());

    /// <summary>Test seam. Production callers cannot supply time.</summary>
    internal BrokerApprovalTicket Decide(
        string requestId,
        string capability,
        BrokerApprovalDecision decision,
        DateTimeOffset now)
        => DecideCore(requestId, capability, decision, now);

    /// <summary>App-only. The vault freezes eligible members and revalidates them after authentication.</summary>
    public BrokerApprovalTicket DecideGroup(string requestId, string capability, TimeSpan duration, string group,
        IReadOnlyDictionary<string, DateTimeOffset?> members, Func<IDisposable> validateMembers)
        => DecideCore(requestId, capability, BrokerApprovalDecision.TimedAllow(duration), _clock(), group,
            new Dictionary<string, DateTimeOffset?>(members, StringComparer.Ordinal), validateMembers);

    private BrokerApprovalTicket DecideCore(string requestId, string capability, BrokerApprovalDecision decision,
        DateTimeOffset now, string? group = null, IReadOnlyDictionary<string, DateTimeOffset?>? members = null,
        Func<IDisposable>? validateMembers = null)
    {
        var context = WithEntry(requestId, capability, now, entry => (Entry: entry, _readAuthenticationEnabled, _allowanceRevocationVersion));
        var entry = context.Entry;
        if (entry.State != BrokerRequestState.Pending)
        {
            throw new BrokerApprovalException(BrokerApprovalError.InvalidDecision);
        }
        if (members is not null && (members.Count == 0 || !members.ContainsKey(entry.Request.CredentialId)
            || string.IsNullOrWhiteSpace(group))) throw new BrokerApprovalException(BrokerApprovalError.InvalidDecision);
        if (decision.Kind == BrokerApprovalDecisionKind.TimedAllow)
        {
            if (entry.Request.Operation != BrokerApprovalOperation.Read)
            {
                throw new BrokerApprovalException(BrokerApprovalError.InvalidDecision);
            }
            if (decision.Duration is { } duration && !ValidDuration(duration))
            {
                throw new BrokerApprovalException(BrokerApprovalError.InvalidDecision);
            }
        }
        if (decision.Kind != BrokerApprovalDecisionKind.Deny
            && (entry.Request.Operation != BrokerApprovalOperation.Read || context._readAuthenticationEnabled))
        {
            var purpose = entry.Request.Operation == BrokerApprovalOperation.Read
                ? BrokerAuthenticationPurpose.ReadApproval
                : BrokerAuthenticationPurpose.WriteApproval;
            Func<BrokerAuthenticationPurpose, bool> authenticate;
            lock (_observerLock)
            {
                authenticate = _authenticate;
            }
            // Authentication runs outside the state lock; the later updateEntry
            // re-checks the request is still pending.
            if (!authenticate(purpose))
            {
                throw new BrokerApprovalException(BrokerApprovalError.AuthenticationFailed);
            }
        }
        // A slow authentication must not let the approval outlive its deadline.
        using var groupScope = validateMembers?.Invoke();
        var verifiedAt = decision.Kind == BrokerApprovalDecisionKind.Deny ? now : Max(now, _clock());
        if (members is not null && members.Values.Any(expiry => expiry is { } date && date <= verifiedAt))
            throw new BrokerApprovalException(BrokerApprovalError.InvalidDecision);

        return UpdateEntry(requestId, capability, verifiedAt, entry =>
        {
            if (members is not null && context._allowanceRevocationVersion != _allowanceRevocationVersion)
                throw new BrokerApprovalException(BrokerApprovalError.InvalidDecision);
            if (entry.State != BrokerRequestState.Pending)
            {
                throw new BrokerApprovalException(BrokerApprovalError.InvalidDecision);
            }
            switch (decision.Kind)
            {
                case BrokerApprovalDecisionKind.Deny:
                    entry.State = BrokerRequestState.Denied;
                    break;
                case BrokerApprovalDecisionKind.Once:
                    entry.State = BrokerRequestState.Approved;
                    entry.ApprovedByTimedAllowance = false;
                    break;
                case BrokerApprovalDecisionKind.TimedAllow:
                    var windowEnd = verifiedAt + (decision.Duration ?? _defaultTimedAllowance);
                    var effectiveWindowEnd = entry.CredentialExpiresAt is { } credentialExpiresAt
                        ? Min(windowEnd, credentialExpiresAt)
                        : windowEnd;
                    if (members is not null)
                    {
                        foreach (var expiry in members.Values)
                            if (expiry is { } date) effectiveWindowEnd = Min(effectiveWindowEnd, date);
                        var allowance = new TimedAllowance(effectiveWindowEnd, group);
                        foreach (var id in members.Keys) _timedAllowances[id] = allowance;
                        foreach (var other in _entriesByOperationId.Values)
                        {
                            if (other.RequestId == entry.RequestId || other.State != BrokerRequestState.Pending
                                || other.Request.Operation != BrokerApprovalOperation.Read || !members.ContainsKey(other.Request.CredentialId)) continue;
                            other.State = BrokerRequestState.Approved;
                            other.ApprovedByTimedAllowance = true;
                            other.ExpiresAt = Min(other.ExpiresAt, effectiveWindowEnd);
                        }
                    }
                    else _timedAllowances[entry.Request.CredentialId] = new TimedAllowance(effectiveWindowEnd);
                    entry.ExpiresAt = Min(entry.ExpiresAt, effectiveWindowEnd);
                    entry.State = BrokerRequestState.Approved;
                    entry.ApprovedByTimedAllowance = true;
                    break;
            }
        });
    }
}
