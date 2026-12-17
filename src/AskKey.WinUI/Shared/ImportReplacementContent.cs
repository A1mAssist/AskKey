using AskKey.Vault;

namespace AskKeyApp;

internal static class ImportReplacementContent
{
    public static IReadOnlyList<ApprovalDetailRow> Build(IReadOnlyList<CredentialComponentInput> imported,
        ManagedTextCredential credential)
    {
        var current = CredentialImportReplacement.ExistingComponents(credential);
        var saved = CredentialBundleValidator.ValidatedComponents(CredentialImportReplacement.Components(
            CredentialBundleValidator.ValidatedComponents(imported), current));
        var byName = current.GroupBy(component => Key(component.Name))
            .ToDictionary(group => group.Key, group => group.First());
        var rows = new List<ApprovalDetailRow>();
        foreach (var component in saved)
        {
            var previous = byName.GetValueOrDefault(Key(component.Name));
            var lines = new List<string> { Loc.T(previous is null ? "New" : "Replaced") };
            lines.Add(previous is not null && previous.Delivery != component.Delivery
                ? Loc.F("Delivery: {0} → {1}", ApprovalDetailsContent.DeliveryText(previous.Delivery),
                    ApprovalDetailsContent.DeliveryText(component.Delivery))
                : ApprovalDetailsContent.DeliveryText(component.Delivery));
            lines.Add(Loc.F("Masking: {0}", ApprovalDetailsContent.MaskingText(component.Masked)));
            rows.Add(new ApprovalDetailRow(ApprovalText.Escape(component.Name), string.Join("\n", lines)));
        }
        var names = saved.Select(component => Key(component.Name)).ToHashSet();
        rows.AddRange(current.Where(component => !names.Contains(Key(component.Name)))
            .Select(component => new ApprovalDetailRow(ApprovalText.Escape(component.Name),
                Loc.T("Removed") + "\n" + ApprovalDetailsContent.DeliveryText(component.Delivery))));
        return rows;
    }

    private static string Key(string name) => CredentialName.Normalized(name.Trim());
}
