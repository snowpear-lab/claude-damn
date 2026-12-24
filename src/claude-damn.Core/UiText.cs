using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeDamn.Core;

/// <summary>
/// English for the interface. The program writes Chinese everywhere, and text is translated only when it is shown,
/// so logs, checks and comparisons do not depend on the language. Resources/ui-en.json maps each Chinese template to English.
/// </summary>
public static partial class UiText
{
    private const int MaxCache = 4000;
    private const int MaxDepth = 4;
    private static readonly Lazy<Dictionary<string, Template[]>> Templates = new(Load);
    private static readonly ConcurrentDictionary<string, string> Cache = new();

    /// <summary>Off: <see cref="Show"/> returns its text unchanged.</summary>
    public static bool English { get; set; }

    /// <summary>The text for the current language.</summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(text))]
    public static string? Show(string? text) => English && text is not null ? ToEnglish(text) : text;

    /// <summary>Known parts in English. Names and other unknown text stay as they are.</summary>
    public static string ToEnglish(string text)
    {
        if (!text.Any(IsHan)) return text;
        if (Cache.TryGetValue(text, out var known)) return known;
        var english = Translate(text);
        if (Cache.Count > MaxCache) Cache.Clear();
        return Cache[text] = OneOf().Replace(english, "1 $1$2");
    }

    // "1 processes" reads wrong; the templates are written for larger numbers.
    [GeneratedRegex(@"(?<![\w.,:/])1 (?:(process)es|(connection|program|session|domain|minute|second|hour|time|day|point|item|note|error|target|hit|rule|adapter|exit|candidate|sample)s)\b")]
    private static partial Regex OneOf();

    private static string Translate(string text)
    {
        // Cover would also find these, but most texts are one plain entry.
        if (Templates.Value.TryGetValue(text[..1], out var candidates)
            && candidates.FirstOrDefault(t => t.Holes == 0 && t.Literals[0] == text) is { } exact) return exact.English;
        var covers = new Dictionary<string, Cover>();
        var whole = CoverOf(text, 0, covers);
        if (!text.Contains('\n') || whole is { Missed: 0, Lost: 0 }) return whole.Usable ? whole.Text : text;
        var lines = text.Split('\n').Select(line => CoverOf(line, 0, covers)).ToArray();
        if (whole.Usable && lines.Sum(line => line.Score) <= whole.Score) return whole.Text;
        return string.Join('\n', text.Split('\n').Zip(lines, (line, cover) => cover.Usable ? cover.Text : line));
    }

    /// <param name="Matched">Han characters replaced by English.</param>
    /// <param name="Missed">Han characters outside every template.</param>
    /// <param name="Lost">Han characters kept inside a hole, usually a name.</param>
    /// <param name="Score">Higher for more translated text in fewer and longer parts.</param>
    private sealed record Cover(string Text, int Matched, int Missed, int Lost, double Score)
    {
        public bool Usable => Matched > 0 ? Matched >= 2 * Missed : Missed + Lost == 0;
    }

    private static Cover CoverOf(string text, int depth, Dictionary<string, Cover> covers)
    {
        if (!text.Any(IsHan)) return new(Punctuation(text), 0, 0, 0, 0);
        if (covers.TryGetValue(text, out var known)) return known;
        if (depth >= MaxDepth) return new(text, 0, 0, text.Count(IsHan), -0.5 * text.Count(IsHan));

        // Both cover text[i..], joined from the end: kept leaves text[i] as it is, replaced starts a piece there.
        // One run of Han characters is replaced completely or not at all, so a name never changes in part.
        var kept = new double[text.Length + 1];
        var replaced = new (double Score, int Next, Piece? Piece)[text.Length + 1];
        replaced[text.Length] = (double.NegativeInfinity, 0, null);
        bool Joined(int at) => at > 0 && at < text.Length && IsHan(text[at - 1]) && IsHan(text[at]);
        for (var i = text.Length - 1; i >= 0; i--)
        {
            kept[i] = (Joined(i + 1) ? kept[i + 1] : Math.Max(kept[i + 1], replaced[i + 1].Score)) - (IsHan(text[i]) ? 1 : 0);
            replaced[i] = (double.NegativeInfinity, 0, null);
            foreach (var template in Candidates(text, i))
                foreach (var match in template.Match(text, i))
                {
                    var covered = match.Holes.Select(hole => CoverOf(hole, depth + 1, covers)).ToArray();
                    var piece = new Piece(template, match.Holes, covered);
                    var score = piece.Score + (Joined(match.End) ? replaced[match.End].Score : Math.Max(kept[match.End], replaced[match.End].Score));
                    if (score >= replaced[i].Score) replaced[i] = (score, match.End, piece);
                }
        }

        var output = new StringBuilder();
        int matched = 0, missed = 0, lost = 0;
        for (var i = 0; i < text.Length;)
        {
            var (score, next, piece) = replaced[i];
            // Within a run, what follows a piece is a piece too.
            if (piece is null || score < kept[i] && !Joined(i))
            {
                var start = i++;
                while (i < text.Length && (Joined(i) || replaced[i].Piece is null || replaced[i].Score < kept[i])) i++;
                var raw = text[start..i];
                missed += raw.Count(IsHan);
                Append(output, raw.Any(IsHan) ? raw : Punctuation(raw));
                continue;
            }
            matched += piece.Matched;
            lost += piece.Lost;
            Append(output, piece.Text, sentence: true);
            i = next;
        }
        var cover = new Cover(output.ToString(), matched, missed, lost, Math.Max(kept[0], replaced[0].Score));
        return covers[text] = cover;
    }

    private static IEnumerable<Template> Candidates(string text, int i)
    {
        if (Templates.Value.TryGetValue(text[i].ToString(), out var literal))
            foreach (var template in literal) yield return template;
        // A value at the start of a template can begin only where a new part begins.
        if ((i == 0 || IsBoundary(text[i - 1])) && Templates.Value.TryGetValue("", out var open))
            foreach (var template in open) yield return template;
    }

    private static bool IsHan(char c) => c is >= '\u4e00' and <= '\u9fff';
    private static bool IsBoundary(char c) => "\n。，；：、·（）() 【】「」/|;:,".Contains(c);

    // Words that keep their capital letter in the middle of a sentence.
    private static readonly HashSet<string> Names =
        ["Claude", "Clash", "Windows", "Desktop", "Git", "Mihomo", "Edge", "Chrome", "Spamhaus", "Script", "Merge", "Settings", "Tools"];

    private static void Append(StringBuilder output, string part, bool sentence = false)
    {
        if (part.Length == 0) return;
        if (sentence && part.Length > 1 && char.IsAsciiLetterUpper(part[0]) && char.IsAsciiLetterLower(part[1])
            && output.ToString().TrimEnd(' ') is [.., var before] && (char.IsAsciiLetterOrDigit(before) || before == ',')
            && !Names.Contains(string.Concat(part.TakeWhile(char.IsAsciiLetter)))) part = char.ToLowerInvariant(part[0]) + part[1..];
        if (output.Length > 0)
        {
            var last = output[^1];
            if (char.IsAsciiLetterOrDigit(part[0]) && (char.IsAsciiLetterOrDigit(last) || ".!?,;:)".Contains(last))
                || part[0] == '(' && char.IsAsciiLetterOrDigit(last)) output.Append(' ');
        }
        output.Append(part);
    }

    private static string Punctuation(string text)
    {
        if (!text.Any(c => c is >= '\u3000' and <= '\u303f' or >= '\uff00' and <= '\uffef')) return text;
        var output = new StringBuilder(text.Length + 4);
        for (var i = 0; i < text.Length; i++)
        {
            var mapped = text[i] switch
            {
                '，' or '、' => ", ", '。' => ". ", '；' => "; ", '：' => ": ", '（' => " (", '）' => ")",
                '！' => "! ", '？' => "? ", '「' or '」' => "\"", '【' => "[", '】' => "]", _ => null
            };
            if (mapped is null) { output.Append(text[i]); continue; }
            var end = i == text.Length - 1 || char.IsWhiteSpace(text[i + 1]);
            output.Append(end && mapped is not ", " ? mapped.TrimEnd() : mapped);
        }
        return output.ToString();
    }

    private sealed class Piece(Template template, string[] holes, Cover[] covered)
    {
        public int Matched { get; } = template.Han + covered.Sum(c => c.Matched);
        public int Lost { get; } = covered.Sum(c => c.Lost + c.Missed);
        // Of two equal parts, the one with more fixed text (such as a colon) fits better.
        public double Score { get; } = template.Han + covered.Sum(c => c.Score + c.Missed * 0.5) + 0.02 * template.Literals.Sum(l => l.Length) - 0.3;
        public string Text => template.Fill(holes.Zip(covered, (hole, cover) => cover.Usable ? cover.Text : hole).ToArray());
    }

    private sealed record Match(int End, string[] Holes);

    private sealed class Template
    {
        private readonly int[] _order;

        public Template(string chinese, string english)
        {
            var (literals, order) = Split(chinese);
            Literals = literals;
            _order = order;
            English = english;
            Han = literals.Sum(part => part.Count(IsHan));
        }

        /// <summary>The fixed text around the holes: one more than there are holes.</summary>
        public string[] Literals { get; }
        public int Holes => _order.Length;
        public string English { get; }
        public int Han { get; }

        /// <summary>Each hole takes the shortest text. The last part is also tried at the end of the text.</summary>
        public IEnumerable<Match> Match(string text, int start)
        {
            if (string.CompareOrdinal(text, start, Literals[0], 0, Literals[0].Length) != 0) yield break;
            var at = start + Literals[0].Length;
            if (Holes == 0) { yield return new(at, []); yield break; }
            var holes = new string[_order.Length];
            for (var k = 1; k < Literals.Length - 1; k++)
            {
                // Two holes side by side: the first takes everything up to the next fixed text.
                var next = Literals[k].Length == 0 ? at : text.IndexOf(Literals[k], at, StringComparison.Ordinal);
                if (next < 0) yield break;
                holes[k - 1] = text[at..next];
                at = next + Literals[k].Length;
            }
            var last = Literals[^1];
            var ends = new SortedSet<int>();
            if (last.Length > 0)
            {
                var first = text.IndexOf(last, at, StringComparison.Ordinal);
                if (first < 0) yield break;
                ends.Add(first);
                if (text.EndsWith(last, StringComparison.Ordinal) && text.Length - last.Length >= at) ends.Add(text.Length - last.Length);
            }
            else
            {
                ends.Add(text.Length);
                for (var i = at; i < text.Length; i++) if (IsBoundary(text[i])) ends.Add(i);
            }
            foreach (var end in ends)
            {
                var values = (string[])holes.Clone();
                values[^1] = text[at..end];
                if (last.Length == 0 && Literals.Length == 2 && Literals[0].Length == 0) continue;
                yield return new(end + last.Length, Ordered(values));
            }
        }

        private string[] Ordered(string[] values)
        {
            var byNumber = new string[_order.Max() + 1];
            Array.Fill(byNumber, "");
            for (var i = 0; i < values.Length; i++) byNumber[_order[i]] = values[i];
            return byNumber;
        }

        public string Fill(string[] values)
        {
            if (values.Length == 0) return English;
            var output = new StringBuilder();
            var (literals, order) = Split(English);
            output.Append(literals[0]);
            for (var i = 0; i < order.Length; i++) output.Append(values[order[i]]).Append(literals[i + 1]);
            return output.ToString();
        }

        private static (string[] Literals, int[] Order) Split(string template)
        {
            var literals = new List<string>();
            var order = new List<int>();
            var part = new StringBuilder();
            for (var i = 0; i < template.Length; i++)
            {
                var c = template[i];
                if (c is '{' or '}' && i + 1 < template.Length && template[i + 1] == c) { part.Append(c); i++; }
                else if (c == '{')
                {
                    var close = template.IndexOf('}', i);
                    order.Add(int.Parse(template.AsSpan(i + 1, close - i - 1), CultureInfo.InvariantCulture));
                    literals.Add(part.ToString());
                    part.Clear();
                    i = close;
                }
                else part.Append(c);
            }
            literals.Add(part.ToString());
            return ([.. literals], [.. order]);
        }
    }

    private static Dictionary<string, Template[]> Load()
    {
        using var stream = typeof(UiText).Assembly.GetManifestResourceStream("ClaudeDamn.Core.ui-en.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!
            .Select(pair => new Template(pair.Key, pair.Value))
            .GroupBy(template => template.Literals[0] is { Length: > 0 } first ? first[..1] : "")
            .ToDictionary(group => group.Key, group => group.ToArray());
    }
}
