namespace AskKeyApp.Tests;

public sealed class ReleaseNotesTests
{
    [Fact]
    public void SelectsLanguageHeadingsWithoutTheOtherLanguage()
    {
        const string notes = "Intro\n## English\n### Added\nBackup\n## 中文\n### 新增\n备份";
        Assert.Equal("### Added\nBackup", ReleaseNotes.Select(notes, false));
        Assert.Equal("### 新增\n备份", ReleaseNotes.Select(notes, true));
    }

    [Fact]
    public void ReadsExistingReleaseFormatAndFallsBackForSingleLanguage()
    {
        const string notes = "## Ask Key 1.0.4\nFixes\n\n---\n\n## Ask Key 1.0.4\n修复";
        Assert.Equal("## Ask Key 1.0.4\n修复", ReleaseNotes.Select(notes, true));
        Assert.Equal("## Ask Key 1.0.4\nFixes", ReleaseNotes.Select(notes, false));
        Assert.Equal("Only English", ReleaseNotes.Select("Only English", true));
        Assert.Equal("Fix\n- A new feature", ReleaseNotes.PlainText("## Fix\n- A **new** [feature](https://example.com)"));
    }
}
