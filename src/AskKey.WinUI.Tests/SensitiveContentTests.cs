using AskKey.Vault;

namespace AskKeyApp.Tests;

public sealed class SensitiveContentTests
{
    [Fact]
    public void EditorDraftClearsBothTextAndFileContents()
    {
        var text = new CredentialEditorWindow.ComponentDraft("TOKEN") { Value = "synthetic" };
        var bytes = new byte[] { 1, 2, 3 };
        var file = new CredentialEditorWindow.ComponentDraft("FILE", isFile: true);
        file.SetFile("test.bin", bytes);
        text.ClearSensitiveContent();
        file.ClearSensitiveContent();
        Assert.Equal("", text.Value);
        Assert.False(text.HasValue);
        Assert.False(file.HasValue);
        Assert.Equal(new byte[3], bytes);
    }

    [Fact]
    public void ImportRowsCannotRevealClearedContentsAgain()
    {
        var text = ImportCredentialWindow.ImportRow.Text("TOKEN", "synthetic", "TOKEN");
        text.Revealed = true;
        var bytes = new byte[] { 1, 2, 3 };
        var file = ImportCredentialWindow.ImportRow.File(new FileImport.FrozenFile("test.bin", bytes));
        text.ClearSensitiveContent();
        file.ClearSensitiveContent();
        Assert.False(text.Revealed);
        text.Revealed = true;
        Assert.Equal("", text.ValueDisplay);
        Assert.Equal(new byte[3], bytes);
    }
}
