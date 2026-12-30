namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static class SpeechTranscript
{

    internal const double PartSeconds = 60;

    internal const double OverlapSeconds = 1.5;

    internal const int MinConversationWords = 8;

    internal const int MaxNoConversationWords = 60;

    internal static readonly string[] Languages = { "cs-CZ", "sk-SK", "en-US", "de-DE" };

    private const double NewTurnGapSeconds = 8;
    private const int LongParagraphWords = 90;

    internal sealed class Word
    {
        public double Start;
        public double End;
        public string Text;
        public string Voice;
    }

    internal sealed class Voices
    {

        public string Kind = "conversation";

        public Dictionary<string, string> Labels = new Dictionary<string, string>(StringComparer.Ordinal);
    }

    private static readonly Regex DedicatedModel = new Regex(@"^gemini-(?:\d+(?:\.\d+)?-)?transcribe(?:-\d+(?:\.\d+)?)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool IsSpeechModel(string model)
    {
        var (prefix, bare) = AiGatewayClient.SplitModel(model);
        return prefix == "gemini" && bare != null && DedicatedModel.IsMatch(bare);
    }

    internal static string AudioMime(string mimeType)
    {
        switch ((mimeType ?? "").ToLowerInvariant())
        {
            case "video/mp4":
            case "video/quicktime": return "audio/mp4";
            case "video/webm": return "audio/webm";
            default: return mimeType;
        }
    }

    internal static List<Word> PartWords(IEnumerable<AiGatewayClient.SpeechWord> words, int partIndex, double audioStart,
        double coreStart, double coreEnd)
    {
        var result = new List<Word>();
        foreach (var w in words ?? Enumerable.Empty<AiGatewayClient.SpeechWord>())
        {
            var start = audioStart + w.Start;
            if (string.IsNullOrWhiteSpace(w.Text) || start < coreStart || start >= coreEnd)
                continue;
            result.Add(new Word
            {
                Start = start,
                End = Math.Max(start, audioStart + w.End),
                Text = w.Text.Trim(),
                Voice = partIndex.ToString(CultureInfo.InvariantCulture) + VoiceLetter(w.Speaker),
            });
        }
        return result;
    }

    private static char VoiceLetter(string speaker)
    {
        var colon = (speaker ?? "").LastIndexOf(':');
        return colon >= 0 && int.TryParse(speaker.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n < 25
            ? (char)('a' + n)
            : 'z';
    }

    internal static string Stamp(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, Math.Floor(seconds)));
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    private sealed class Paragraph
    {
        public string Key;
        public double Start;
        public double End;
        public int Count;
        public StringBuilder Text = new StringBuilder();
    }

    private static List<Paragraph> Group(IEnumerable<Word> words, Func<Word, string> keyOf, bool breakLong)
    {
        var result = new List<Paragraph>();
        Paragraph current = null;
        foreach (var w in words)
        {
            var key = keyOf(w);
            if (current == null || current.Key != key || w.Start - current.End >= NewTurnGapSeconds
                || (breakLong && current.Count >= LongParagraphWords && EndsSentence(current.Text)))
            {
                current = new Paragraph { Key = key, Start = w.Start };
                result.Add(current);
            }
            if (current.Text.Length > 0)
                current.Text.Append(' ');
            current.Text.Append(w.Text);
            current.End = w.End;
            current.Count++;
        }
        return result;
    }

    private static bool EndsSentence(StringBuilder text) => text.Length > 0 && ".?!".IndexOf(text[text.Length - 1]) >= 0;

    internal static string VoiceInput(IReadOnlyList<Word> words) =>
        string.Join("\n", Group(words, w => w.Voice, breakLong: false).Select(p => $"{p.Key} [{Stamp(p.Start)}] {p.Text}"));

    internal static Voices ParseVoices(string answer)
    {
        var from = (answer ?? "").IndexOf('{');
        var to = (answer ?? "").LastIndexOf('}');
        if (from < 0 || to <= from)
            return null;
        try
        {
            using var doc = JsonDocument.Parse(answer.Substring(from, to - from + 1));
            if (!doc.RootElement.TryGetProperty("labels", out var labels) || labels.ValueKind != JsonValueKind.Object)
                return null;
            var result = new Voices();
            if (doc.RootElement.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String)
                result.Kind = (kind.GetString() ?? "").Trim().ToLowerInvariant();
            foreach (var label in labels.EnumerateObject())
                if (label.Value.ValueKind == JsonValueKind.String)
                    result.Labels[label.Name.Trim()] = (label.Value.GetString() ?? "").Trim().ToUpperInvariant();
            return result;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string Render(IReadOnlyList<Word> words, Voices voices, string seller, string customer, double durationSec)
    {
        var kind = voices?.Kind ?? "conversation";
        if (words.Count < MinConversationWords || (kind == "none" && words.Count <= MaxNoConversationWords))
            return NoConversation(words, durationSec);

        var sb = new StringBuilder();
        if (kind == "dictation")
        {
            sb.Append("<h2>Sales Notes</h2>");
            foreach (var p in Group(words, w => "", breakLong: true))
                AppendParagraph(sb, p, null);
            return sb.ToString();
        }

        var onePart = words.Select(w => PartOf(w.Voice)).Distinct().Count() == 1;
        string NameOf(Word w)
        {
            if (voices == null)
                return onePart ? "Speaker " + (w.Voice[w.Voice.Length - 1] - 'a' + 1).ToString(CultureInfo.InvariantCulture) : "";
            if (!voices.Labels.TryGetValue(w.Voice, out var role))
                return "";
            if (role == "S") return string.IsNullOrWhiteSpace(seller) ? "Seller" : seller.Trim();
            if (role == "C") return string.IsNullOrWhiteSpace(customer) ? "Customer" : customer.Trim();
            return role.Length > 1 && role[0] == 'O' && role.Skip(1).All(char.IsDigit) ? "Speaker " + role.Substring(1) : "";
        }

        sb.Append("<h2>Transcript</h2>");
        foreach (var p in Group(words, NameOf, breakLong: true))
            AppendParagraph(sb, p, p.Key);
        return sb.ToString();
    }

    private static string PartOf(string voice) => voice.Substring(0, voice.Length - 1);

    private static void AppendParagraph(StringBuilder sb, Paragraph p, string name)
    {
        sb.Append("\n<p>[").Append(Stamp(p.Start)).Append("] ");
        if (!string.IsNullOrEmpty(name))
            sb.Append("<strong>").Append(Clean(name)).Append(":</strong> ");
        sb.Append(Clean(p.Text.ToString())).Append("</p>");
    }

    private static string NoConversation(IReadOnlyList<Word> words, double durationSec)
    {
        var heard = string.Join(" ", words.Select(w => w.Text));
        if (heard.Length > 250)
            heard = heard.Substring(0, 250) + "...";
        return $"<p>[00:00] {Transcription.NoConversationMarker} nobody talks to anybody in the recording"
            + (durationSec > 0 ? $" ({durationSec.ToString("0", CultureInfo.InvariantCulture)} s)" : "")
            + (heard.Length > 0 ? $". Heard: {Clean(heard)}" : "") + "]</p>";
    }

    private static string Clean(string text) =>
        text.Replace(" \u2014 ", " - ").Replace("\u2014", " - ").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}
