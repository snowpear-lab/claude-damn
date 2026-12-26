using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace ClaudeDamn.App.Shell;

/// <summary>Shows the Markdown that release notes use: headings, lists, bold, code and links (as plain text).</summary>
internal sealed partial class ReleaseNotesPanel : StackPanel
{
    [GeneratedRegex(@"^(?<indent>\s*)(?:(?<head>#{1,6})\s+|(?<bullet>[-*])\s+|(?<number>\d+\.)\s+)?(?<text>.*)$")]
    private static partial Regex Line();

    [GeneratedRegex(@"\*\*(?<bold>.+?)\*\*|`(?<code>[^`]+)`|\[(?<link>[^\]]+)\]\([^)]*\)")]
    private static partial Regex Inline();

    internal ReleaseNotesPanel(string notes)
    {
        Tag = UiLanguage.Original;
        foreach (var raw in notes.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var line = Line().Match(raw.TrimEnd());
            var level = line.Groups["head"].Length;
            var marker = line.Groups["bullet"].Success ? "•" : line.Groups["number"].Value;
            var text = new TextBlock { FontSize = 14, TextWrapping = TextWrapping.Wrap, LineHeight = level > 0 ? double.NaN : 22 };
            text.SetResourceReference(TextBlock.ForegroundProperty, level > 0 ? "ShellTextBrush" : "ShellTextSecondaryBrush");
            if (level > 0)
            {
                text.FontSize = level switch { 1 => 18, 2 => 16, _ => 15 };
                text.FontWeight = FontWeights.SemiBold;
                Fill(text, line.Groups["text"].Value);
                text.Margin = new(0, Children.Count == 0 ? 0 : level == 1 ? 22 : 14, 0, 4);
                Children.Add(text);
                continue;
            }
            Fill(text, line.Groups["text"].Value);
            if (marker.Length == 0)
            {
                text.Margin = new(0, 2, 0, 4);
                Children.Add(text);
                continue;
            }
            // The text of a list item stays clear of its marker when it wraps.
            var bullet = new TextBlock { Text = marker, Width = 20, LineHeight = 22 };
            bullet.SetResourceReference(TextBlock.ForegroundProperty, "ShellTextSecondaryBrush");
            DockPanel.SetDock(bullet, Dock.Left);
            Children.Add(new DockPanel { Margin = new(line.Groups["indent"].Length * 8, 2, 0, 2), Children = { bullet, text } });
        }
    }

    private static void Fill(TextBlock block, string text)
    {
        var inlines = block.Inlines;
        var at = 0;
        foreach (Match part in Inline().Matches(text))
        {
            if (part.Index > at) inlines.Add(new Run(text[at..part.Index]));
            at = part.Index + part.Length;
            if (part.Groups["bold"].Success) inlines.Add(new Run(part.Groups["bold"].Value.Replace("`", ""))
            {
                // Without its own size, a bold part is drawn in the default size of 12.
                FontWeight = FontWeights.SemiBold, FontSize = block.FontSize
            });
            else inlines.Add(new Run(part.Groups["code"].Success ? part.Groups["code"].Value : part.Groups["link"].Value));
        }
        if (at < text.Length) inlines.Add(new Run(text[at..]));
    }
}
