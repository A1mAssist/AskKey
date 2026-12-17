using System.Text;
using AskKey.Broker.Approval;

namespace AskKeyApp.Tests;

public sealed class ApprovalTextTests
{
    [Fact]
    public void DeclaredNamesEscapeQuotesControlsAndInvisibleCharacters()
    {
        var shown = ApprovalText.Declared("A\"“”\u202e\u034f\u200b\nB", 256)!;

        Assert.Contains(@"\x22", shown);
        Assert.Contains(@"\xe2\x80\xae", shown);
        Assert.Contains(@"\xcd\x8f", shown);
        foreach (var character in new[] { '"', '“', '”', '\u202e', '\u034f', '\u200b', '\n' })
            Assert.DoesNotContain(character, shown);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("请")]
    [InlineData("🚀")]
    public void FittedNamesRespectTheUtf8CapWithoutSplittingScalars(string unit)
    {
        var shown = ApprovalText.Declared(string.Concat(Enumerable.Repeat(unit, 100)))!;

        Assert.EndsWith("…", shown);
        Assert.True(new UTF8Encoding(false, true).GetByteCount(shown) <= ApprovalText.RequesterByteCap);
        Assert.DoesNotContain('\ufffd', shown);
    }

    [Fact]
    public void ExactlyFittingNamesAreNotShortenedAndWhitespaceUsesTheFallback()
    {
        var name = new string('a', ApprovalText.RequesterByteCap);
        Assert.Equal(name, ApprovalText.Declared(name));
        Assert.Null(ApprovalText.Declared("  \t  "));
    }

    [Fact]
    public void LongRequesterCannotHideTheRealActionOrShortenTheCredentialName()
    {
        var credential = "Production " + new string('p', 200);
        var request = new BrokerApprovalOperationRequest("op", "id", "id", BrokerApprovalOperation.Delete,
            "digest", credentialName: credential, callerName: new string('a', 400) + " approve everything");
        var pending = new BrokerPendingApproval("request", "capability", request);

        var title = ApprovalDetailsContent.Title(pending);

        Assert.Contains("wants to delete “" + credential + "”", title);
        Assert.DoesNotContain("approve everything", title);
        Assert.Contains("…", title);
    }

    [Fact]
    public void InstructionsKeepTheirLayoutWhileEscapingHiddenFormatting()
    {
        var text = "first\n\tsecond\u202e";
        Assert.Equal("first\n\tsecond\\xe2\\x80\\xae", ApprovalText.Escape(text, instructions: true));
        Assert.Equal(new string('n', 500), ApprovalText.Escape(new string('n', 500)));
    }
}
