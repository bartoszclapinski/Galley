using System.Text.Json;

namespace Galley.Core.Events;

public static class ToolInput
{
    /// <summary>The most telling part of a tool call's input: a file name, a description, a command or a pattern.</summary>
    public static string Describe(string inputJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(inputJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return "";
            }

            foreach (var key in (string[])["file_path", "description", "command", "pattern", "globPattern", "path", "url"])
            {
                if (doc.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    var text = value.GetString()!;
                    return key is "file_path" or "path" ? Path.GetFileName(Path.TrimEndingDirectorySeparator(text)) : FirstLine(text);
                }
            }
        }
        catch (JsonException)
        {
        }

        return "";
    }

    public static string FirstLine(string text)
    {
        var line = text.Split('\n')[0].TrimEnd('\r');
        return line.Length <= 120 ? line : line[..120] + " [...]";
    }
}
