using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AskKeyApp;

internal static partial class ReleaseNotes
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(10) };

    public static async Task<string> FetchAsync(string version)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                "https://api.github.com/repos/A1mAssist/AskKey/releases/tags/" + Uri.EscapeDataString("v" + version));
            request.Headers.UserAgent.ParseAdd("AskKey/" + AskKey.Integrations.AskKeyVersion.Current);
            using var response = await Client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.GetProperty("body").GetString() ?? "";
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException
            or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // A missing release description must not disable an otherwise valid update.
            System.Diagnostics.Debug.WriteLine(error);
            return "";
        }
    }

    public static string Select(string markdown, bool chinese)
    {
        var headings = LanguageHeading().Matches(markdown);
        foreach (Match heading in headings)
        {
            var isChinese = heading.Groups[1].Value is not "English" and not "english";
            if (isChinese != chinese) continue;
            var start = heading.Index + heading.Length;
            var next = headings.Cast<Match>().FirstOrDefault(item => item.Index > heading.Index);
            return markdown[start..(next?.Index ?? markdown.Length)].Trim();
        }
        // Older releases separate two same-titled sections with a horizontal rule.
        var sections = Separator().Split(markdown);
        var selected = sections.FirstOrDefault(part => part.Length > 0 && HasChinese().IsMatch(part) == chinese);
        return (selected ?? markdown).Trim();
    }

    public static string PlainText(string markdown)
    {
        var text = Regex.Replace(markdown, @"\[([^\]]+)\]\([^)]+\)", "$1");
        text = Regex.Replace(text, @"(?m)^#{1,6}\s+", "");
        return text.Replace("**", "").Replace("```powershell", "").Replace("```", "").Replace("`", "").Trim();
    }

    [GeneratedRegex(@"(?m)^#{1,2}\s+(English|english|中文|简体中文)\s*\r?$")]
    private static partial Regex LanguageHeading();
    [GeneratedRegex(@"(?m)^\s*---\s*\r?$")]
    private static partial Regex Separator();
    [GeneratedRegex(@"[\u4e00-\u9fff]")]
    private static partial Regex HasChinese();
}
