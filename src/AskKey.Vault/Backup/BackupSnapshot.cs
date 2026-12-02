using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace AskKey.Vault;

internal sealed record BackupCredential(string Name, CredentialPayloadKind Kind,
    IReadOnlyList<CredentialComponentInput> Components, string UsageInstructions, string PrivateNotes,
    string? Group, CredentialPermission Permission, DateTimeOffset? ExpiresAt,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? DeletedAt)
{
    internal bool SameContent(BackupCredential other)
        => Kind == other.Kind && UsageInstructions == other.UsageInstructions && PrivateNotes == other.PrivateNotes
            && Components.Count == other.Components.Count && Components.Zip(other.Components).All(pair =>
                pair.First.Name == pair.Second.Name && pair.First.Masked == pair.Second.Masked
                && pair.First.Delivery == pair.Second.Delivery && (pair.First.Value, pair.Second.Value) switch
                {
                    (CredentialComponentValue.Text a, CredentialComponentValue.Text b) => a.Value == b.Value,
                    (CredentialComponentValue.File a, CredentialComponentValue.File b) =>
                        a.Filename == b.Filename && a.Bytes.AsSpan().SequenceEqual(b.Bytes),
                    _ => false,
                });
}

internal sealed record BackupSnapshot(DateTimeOffset CreatedAt, string AppVersion,
    IReadOnlyList<string> Groups, IReadOnlyList<BackupCredential> Credentials) : IDisposable
{
    internal byte[] Encode() => JsonSerializer.SerializeToUtf8Bytes(new
    {
        createdAt = Date(CreatedAt), appVersion = AppVersion, groups = Groups,
        credentials = Credentials.Select(c => new
        {
            name = c.Name, payloadKind = c.Kind.WireValue(),
            components = c.Components.Select(component => new
            {
                name = component.Name, value = Value(component.Value), delivery = Delivery(component.Delivery),
                masked = component.Masked,
            }),
            usageInstructions = c.UsageInstructions, privateNotes = c.PrivateNotes, group = c.Group,
            permission = c.Permission.WireValue(), expiresAt = Date(c.ExpiresAt),
            createdAt = Date(c.CreatedAt), updatedAt = Date(c.UpdatedAt), deletedAt = Date(c.DeletedAt),
        }),
    });

    private static string? Date(DateTimeOffset? value) => value is { } date ? CredentialRecord.Timestamp(date) : null;
    private static object Value(CredentialComponentValue value) => value switch
    {
        CredentialComponentValue.Text text => new { type = "text", text = text.Value },
        CredentialComponentValue.File file => (object)new { type = "file", filename = file.Filename, bytes = file.Bytes },
        _ => throw new BackupException(BackupError.InvalidContents),
    };
    private static object Delivery(CredentialComponentDelivery value) => value.Kind switch
    {
        CredentialDeliveryKind.EnvironmentVariable => new { type = "environmentVariable", name = value.Variable },
        CredentialDeliveryKind.TemporaryFile => new { type = "temporaryFile", name = value.Variable },
        _ => (object)new { type = "none" },
    };

    internal static BackupSnapshot Decode(byte[] bytes)
    {
        var credentials = new List<BackupCredential>();
        var fileBuffers = new List<byte[]>();
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            Shape(root, "createdAt", "appVersion", "groups", "credentials");
            var groups = root.GetProperty("groups").EnumerateArray().Select(g => Name(g.GetString()!)).ToArray();
            var groupNames = groups.Select(CredentialName.Normalized).ToHashSet(StringComparer.Ordinal);
            if (groupNames.Count != groups.Length) Invalid();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var c in root.GetProperty("credentials").EnumerateArray())
            {
                Shape(c, "name", "payloadKind", "components", "usageInstructions", "privateNotes", "group",
                    "permission", "expiresAt", "createdAt", "updatedAt", "deletedAt");
                var name = Name(Text(c, "name"));
                if (!names.Add(CredentialName.Normalized(name))) Invalid();
                if (!CredentialPayloadKindExtensions.TryParse(Text(c, "payloadKind"), out var kind)) Invalid();
                if (!CredentialPermissionExtensions.TryParse(Text(c, "permission"), out var permission)) Invalid();
                var components = c.GetProperty("components").EnumerateArray().Select(component =>
                {
                    Shape(component, "name", "value", "delivery", "masked");
                    var v = component.GetProperty("value");
                    CredentialComponentValue value;
                    switch (Text(v, "type"))
                    {
                        case "text":
                            Shape(v, "type", "text");
                            value = new CredentialComponentValue.Text(Text(v, "text"));
                            break;
                        case "file":
                            Shape(v, "type", "filename", "bytes");
                            var file = Convert.FromBase64String(Text(v, "bytes"));
                            fileBuffers.Add(file);
                            value = new CredentialComponentValue.File(Text(v, "filename"), file);
                            break;
                        default: throw new BackupException(BackupError.InvalidContents);
                    }
                    var d = component.GetProperty("delivery");
                    var type = Text(d, "type");
                    Shape(d, type == "none" ? ["type"] : ["type", "name"]);
                    var delivery = type switch
                    {
                        "environmentVariable" => CredentialComponentDelivery.EnvironmentVariable(Text(d, "name")),
                        "temporaryFile" => CredentialComponentDelivery.TemporaryFile(Text(d, "name")),
                        "none" => CredentialComponentDelivery.None,
                        _ => throw new BackupException(BackupError.InvalidContents),
                    };
                    return new CredentialComponentInput(Name(Text(component, "name")), value, delivery,
                        component.GetProperty("masked").GetBoolean());
                }).ToArray();
                _ = CredentialBundleValidator.ValidatedComponents(components);
                if (kind != CredentialPayloadKind.Bundle)
                {
                    if (components.Length != 1) Invalid();
                    var component = components[0];
                    var expectedName = component.Delivery.Variable ?? (kind == CredentialPayloadKind.Text ? "VALUE" : "FILE");
                    if (component.Value.PayloadKind != kind || !component.Masked || component.Name != expectedName
                        || (kind == CredentialPayloadKind.Text && component.Delivery.Kind == CredentialDeliveryKind.TemporaryFile)) Invalid();
                }
                var usage = Text(c, "usageInstructions");
                CredentialFieldValidation.UsageInstructions(usage);
                var group = c.GetProperty("group").ValueKind == JsonValueKind.Null ? null : Name(Text(c, "group"));
                if (group is not null && !groupNames.Contains(CredentialName.Normalized(group))) Invalid();
                credentials.Add(new(name, kind, components, usage, Text(c, "privateNotes"), group, permission,
                    OptionalDate(c, "expiresAt"), RequiredDate(c, "createdAt"), RequiredDate(c, "updatedAt"),
                    OptionalDate(c, "deletedAt")));
            }
            return new(RequiredDate(root, "createdAt"), Text(root, "appVersion"), groups, credentials);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException
            or ArgumentException or KeyNotFoundException or VaultException or BackupException)
        {
            foreach (var file in fileBuffers) CryptographicOperations.ZeroMemory(file);
            throw new BackupException(BackupError.InvalidContents);
        }
    }

    private static void Invalid() => throw new BackupException(BackupError.InvalidContents);
    private static string Text(JsonElement element, string name)
        => element.GetProperty(name).GetString() ?? throw new BackupException(BackupError.InvalidContents);
    private static string Name(string? value)
        => value is not null && value == CredentialName.DisplayName(value) ? value : throw new BackupException(BackupError.InvalidContents);
    private static DateTimeOffset RequiredDate(JsonElement value, string name)
        => DateTimeOffset.ParseExact(Text(value, name), "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
    private static DateTimeOffset? OptionalDate(JsonElement value, string name)
        => value.GetProperty(name).ValueKind == JsonValueKind.Null ? null : RequiredDate(value, name);
    private static void Shape(JsonElement element, params string[] names)
    {
        var properties = element.EnumerateObject().Select(p => p.Name).ToArray();
        if (properties.Length != names.Length || !properties.Order().SequenceEqual(names.Order())) Invalid();
    }
    public void Dispose()
    {
        foreach (var file in Credentials.SelectMany(c => c.Components).Select(c => c.Value).OfType<CredentialComponentValue.File>())
            CryptographicOperations.ZeroMemory(file.Bytes);
    }
}
