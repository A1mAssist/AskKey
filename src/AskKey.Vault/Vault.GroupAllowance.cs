using AskKey.Broker.Approval;

namespace AskKey.Vault;

public sealed class GroupAllowanceProposal
{
    public string Group { get; }
    public IReadOnlyList<string> MemberNames { get; }
    internal IReadOnlyList<CredentialRecord> Members { get; }
    internal Vault Owner { get; }
    internal string RequestId { get; }
    internal GroupAllowanceProposal(Vault owner, string requestId, string group,
        IReadOnlyList<CredentialRecord> members, string[] names)
    {
        Owner = owner; RequestId = requestId; Group = group; Members = members;
        MemberNames = Array.AsReadOnly(names);
    }
}

public sealed partial class Vault
{
    public GroupAllowanceProposal? PrepareGroupAllowance(BrokerPendingApproval pending)
    {
        if (pending.Request.Operation != BrokerApprovalOperation.Read || !EffectivePolicy.TimedAllowanceEnabled) return null;
        var key = RequireKey();
        var records = Store.FetchAllCredentialsIncludingRecycled();
        var source = records.FirstOrDefault(r => r.Id == pending.Request.CredentialId);
        if (source?.EncryptedGroupName is null || !EligibleGroupMember(source)) return null;
        var group = VaultCrypto.Decrypt(source.EncryptedGroupName, key);
        var normalized = CredentialName.Normalized(group);
        var members = records.Where(r => EligibleGroupMember(r) && r.EncryptedGroupName is { } g
            && CredentialName.Normalized(VaultCrypto.Decrypt(g, key)) == normalized).ToArray();
        return members.Length < 2 ? null : new(this, pending.RequestId, group, members,
            members.Select(r => VaultCrypto.Decrypt(r.EncryptedDisplayName, key)).ToArray());
    }

    public BrokerApprovalTicket ApproveGroupAllowance(BrokerPendingApproval pending, GroupAllowanceProposal proposal,
        TimeSpan duration)
    {
        if (!ReferenceEquals(proposal.Owner, this) || proposal.RequestId != pending.RequestId
            || duration.TotalMinutes is not (5 or 10 or 15))
            throw new BrokerApprovalException(BrokerApprovalError.InvalidDecision);
        return ApprovalRequests.DecideGroup(pending.RequestId, pending.Capability, duration, proposal.Group,
            proposal.Members.ToDictionary(r => r.Id, r => r.ExpiresAt is { } expiry ? (DateTimeOffset?)ParseExpiry(expiry) : null),
            () => ValidateGroupAllowance(proposal));
    }

    private bool EligibleGroupMember(CredentialRecord record)
        => record.DeletedAt is null && record.Permission == CredentialPermission.Ask.WireValue()
            && (record.ExpiresAt is null || ParseExpiry(record.ExpiresAt) > CurrentDate);

    private IDisposable ValidateGroupAllowance(GroupAllowanceProposal proposal)
    {
        var wasPaused = AgentAccessGate.BeginExclusiveChange();
        try
        {
            _ = RequireKey();
            if (wasPaused || !EffectivePolicy.TimedAllowanceEnabled)
                throw new BrokerApprovalException(BrokerApprovalError.InvalidDecision);
            foreach (var previous in proposal.Members)
            {
                var current = Store.FetchCredential(previous.Id);
                if (current is null || !EligibleGroupMember(current) || previous.AuthenticationTag is null
                    || current.AuthenticationTag is null || !previous.AuthenticationTag.AsSpan().SequenceEqual(current.AuthenticationTag))
                    throw VaultException.Database("The group changed while this request was open. Review the request again.");
            }
            return new GroupAllowanceScope(AgentAccessGate, wasPaused);
        }
        catch { AgentAccessGate.EndExclusiveChange(wasPaused); throw; }
    }

    private sealed class GroupAllowanceScope(AgentAccessGate gate, bool wasPaused) : IDisposable
    {
        public void Dispose() => gate.EndExclusiveChange(wasPaused);
    }
}
