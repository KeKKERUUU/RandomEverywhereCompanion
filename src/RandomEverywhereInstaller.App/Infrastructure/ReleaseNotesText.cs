namespace RandomEverywhereInstaller.App.Infrastructure;

/// <summary>Select explicit Markdown language sections only; never translate or execute release content.</summary>
internal static class ReleaseNotesText
{
    private sealed record Heading(int Start, int Content, int Level, string Language);

    internal static string Select(string? body, string culture)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;
        var text = body.ReplaceLineEndings("\n");
        var headings = new List<Heading>();
        var offset = 0; char fence = '\0'; var fenceLength = 0;
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.TrimStart(' ');
            var indent = line.Length - trimmed.Length;
            if (indent <= 3 && trimmed.Length >= 3 && trimmed[0] is '`' or '~')
            {
                var count = trimmed.TakeWhile(value => value == trimmed[0]).Count();
                if (count >= 3 && fence == '\0') { fence = trimmed[0]; fenceLength = count; }
                else if (fence == trimmed[0] && count >= fenceLength && string.IsNullOrWhiteSpace(trimmed[count..])) fence = '\0';
            }
            else if (fence == '\0' && indent <= 3 && trimmed.StartsWith('#'))
            {
                var level = trimmed.TakeWhile(value => value == '#').Count();
                if (level <= 6 && trimmed.Length > level && char.IsWhiteSpace(trimmed[level]))
                    headings.Add(new Heading(offset, Math.Min(text.Length, offset + line.Length + 1), level, Language(trimmed[level..])));
            }
            offset += line.Length + 1;
        }
        var ends = Enumerable.Repeat(text.Length, headings.Count).ToArray();
        var open = new Stack<int>();
        for (var index = 0; index < headings.Count; index++)
        {
            while (open.Count > 0 && headings[open.Peek()].Level >= headings[index].Level)
                ends[open.Pop()] = headings[index].Start;
            open.Push(index);
        }
        var sections = headings.Select((heading, index) => (Heading: heading, End: ends[index])).Where(section => section.Heading.Language.Length > 0).ToArray();
        // A nested language heading is ambiguous: preserve the full source instead of hiding content.
        if (sections.Zip(sections.Skip(1), (left, right) => left.End > right.Heading.Start).Any(overlap => overlap)) return body;
        var language = culture.Split('-')[0].ToLowerInvariant();
        bool HasContent(string id) => sections.Any(section => section.Heading.Language == id && !string.IsNullOrWhiteSpace(text[section.Heading.Content..section.End]));
        var chosen = HasContent(language) ? language : HasContent("en") ? "en" : null;
        if (chosen is null) return body;
        var result = new System.Text.StringBuilder(); var position = 0;
        foreach (var section in sections)
        {
            result.Append(text.AsSpan(position, section.Heading.Start - position));
            if (section.Heading.Language == chosen) result.Append(text.AsSpan(section.Heading.Start, section.End - section.Heading.Start));
            position = section.End;
        }
        result.Append(text.AsSpan(position));
        return result.ToString().Trim();
    }

    private static string Language(string label) => label.Trim().TrimEnd('#').Trim().Trim('*', '`').Trim().ToLowerInvariant() switch
    {
        "en" or "en-us" or "en-gb" or "english" => "en",
        "it" or "it-it" or "italiano" or "italian" => "it",
        "de" or "de-de" or "deutsch" or "german" => "de",
        "fr" or "fr-fr" or "français" or "french" => "fr",
        "es" or "es-es" or "español" or "spanish" => "es",
        _ => string.Empty
    };
}
