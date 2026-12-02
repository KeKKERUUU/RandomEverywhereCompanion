using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;

namespace RandomEverywhereInstaller.App.Infrastructure;

/// <summary>Release notes drawn readable (user request of 2026-11-22): headings by size, bold, italic, bullets, inline code, code blocks.
/// The result is a FlowDocument shown read-only in a FlowDocumentScrollViewer: the text stays selectable and copyable; display only, nothing is executed or fetched.</summary>
internal static class MarkdownNotesView
{
    private static readonly Regex Inline = new(@"(\*\*[^*]+\*\*|`[^`]+`|\*[^*\s][^*]*\*)", RegexOptions.Compiled);

    internal static FlowDocument Build(string? markdown, Brush? text = null, Brush? accent = null)
    {
        text ??= Application.Current?.TryFindResource("Brush.Text") as Brush ?? Brushes.White;
        accent ??= new SolidColorBrush(Color.FromRgb(0x6F, 0xA6, 0xC8));
        var document = new FlowDocument { FontFamily = new FontFamily("Segoe UI"), FontSize = 14, Foreground = text, PagePadding = new Thickness(6), Background = Brushes.Transparent, TextAlignment = TextAlignment.Left };
        var fence = false;
        foreach (var raw in (markdown ?? string.Empty).ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal)) { fence = !fence; continue; }
            if (fence) { document.Blocks.Add(Block(line, 13, FontWeights.Normal, text, new Thickness(14, 0, 0, 0), code: true)); continue; }
            if (line.Length == 0) continue;
            var level = trimmed.TakeWhile(c => c == '#').Count();
            if (level is >= 1 and <= 6 && trimmed.Length > level && trimmed[level] == ' ')
            {
                var size = level switch { 1 => 24d, 2 => 20d, 3 => 17d, _ => 15d };
                document.Blocks.Add(Block(trimmed[(level + 1)..].Trim().Trim('#').Trim(), size, FontWeights.Bold, level <= 2 ? accent : text, new Thickness(0, level <= 2 ? 14 : 8, 0, 4)));
            }
            else if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                var indent = Math.Min(3, (line.Length - trimmed.Length) / 2);
                var item = Block("•  " + trimmed[2..], 14, FontWeights.Normal, text, new Thickness(10 + indent * 18, 1, 0, 3));
                document.Blocks.Add(item);
            }
            else document.Blocks.Add(Block(trimmed, 14, FontWeights.Normal, text, new Thickness(0, 1, 0, 3)));
        }
        return document;
    }

    private static Paragraph Block(string content, double size, FontWeight weight, Brush brush, Thickness margin, bool code = false)
    {
        var paragraph = new Paragraph { FontSize = size, FontWeight = weight, Foreground = brush, Margin = margin };
        if (code) paragraph.FontFamily = new FontFamily("Consolas");
        var position = 0;
        foreach (Match match in Inline.Matches(content))
        {
            if (match.Index > position) paragraph.Inlines.Add(new Run(content[position..match.Index]));
            var token = match.Value;
            if (token.StartsWith("**", StringComparison.Ordinal)) paragraph.Inlines.Add(new Run(token[2..^2]) { FontWeight = FontWeights.Bold });
            else if (token[0] == '`') paragraph.Inlines.Add(new Run(token[1..^1]) { FontFamily = new FontFamily("Consolas"), Background = new SolidColorBrush(Color.FromArgb(0x40, 0x80, 0x90, 0xA0)) });
            else paragraph.Inlines.Add(new Run(token[1..^1]) { FontStyle = FontStyles.Italic });
            position = match.Index + match.Length;
        }
        if (position < content.Length) paragraph.Inlines.Add(new Run(content[position..]));
        return paragraph;
    }
}

/// <summary>Binding converter: markdown text in, readable FlowDocument out (used by the notes popups).</summary>
internal sealed class MarkdownNotesConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => MarkdownNotesView.Build(value as string);
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
