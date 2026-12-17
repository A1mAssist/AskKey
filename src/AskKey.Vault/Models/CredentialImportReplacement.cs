namespace AskKey.Vault;

public sealed class CredentialImportReplacementPreview
{
    internal Vault Owner { get; }
    internal byte[] LibraryKey { get; }
    internal byte[] AuthenticationTag { get; }
    public ManagedTextCredential Credential { get; }

    internal CredentialImportReplacementPreview(Vault owner, byte[] libraryKey,
        byte[] authenticationTag, ManagedTextCredential credential)
    {
        Owner = owner;
        LibraryKey = libraryKey;
        AuthenticationTag = authenticationTag.ToArray();
        Credential = credential;
    }
}

public static class CredentialImportReplacement
{
    public static IReadOnlyList<CredentialComponentInput> Components(
        IReadOnlyList<CredentialComponentInput> imported, IReadOnlyList<ManagedCredentialComponent> existing)
    {
        var byName = existing.GroupBy(component => Key(component.Name))
            .ToDictionary(group => group.Key, group => group.First());
        var matches = imported.Select(component => byName.GetValueOrDefault(Key(component.Name))).ToArray();
        var kept = imported.Select((component, index) => matches[index] is { } match
            ? match.Delivery.Kind == CredentialDeliveryKind.EnvironmentVariable
              && component.Value is CredentialComponentValue.File
                ? CredentialComponentDelivery.TemporaryFile(match.Delivery.Variable!)
                : match.Delivery
            : null).ToArray();
        // Retained mappings claim their variables before any newly imported item.
        var claimed = kept.Where(delivery => delivery?.EnvironmentVariableName is not null)
            .Select(delivery => delivery!.EnvironmentVariableName!).ToHashSet(StringComparer.Ordinal);
        return imported.Select((component, index) =>
        {
            var delivery = kept[index] ?? component.Delivery;
            if (matches[index] is null && delivery.EnvironmentVariableName is { } variable
                && !claimed.Add(variable))
            {
                delivery = CredentialComponentDelivery.None;
            }
            return new CredentialComponentInput(component.Name, component.Value, delivery,
                matches[index]?.Masked ?? component.Masked);
        }).ToArray();
    }

    public static IReadOnlyList<ManagedCredentialComponent> ExistingComponents(ManagedTextCredential credential)
    {
        if (credential.PayloadKind == CredentialPayloadKind.Bundle) return credential.Components;
        var fallback = credential.PayloadKind == CredentialPayloadKind.File ? "FILE" : "VALUE";
        string name;
        try { name = CredentialName.DisplayName(credential.EnvironmentVariable ?? fallback); }
        catch (VaultException) { name = fallback; }
        return new[]
        {
            new ManagedCredentialComponent
            {
                Name = name,
                Kind = credential.PayloadKind,
                Delivery = credential.EnvironmentVariable is not { } variable ? CredentialComponentDelivery.None
                    : credential.PayloadKind == CredentialPayloadKind.File
                        ? CredentialComponentDelivery.TemporaryFile(variable)
                        : CredentialComponentDelivery.EnvironmentVariable(variable),
            },
        };
    }

    internal static string Key(string name) => CredentialName.Normalized(name.Trim());
}
