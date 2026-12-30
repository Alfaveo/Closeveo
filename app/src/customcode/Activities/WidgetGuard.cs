namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

public static class WidgetGuard
{
    public const string MarkerPrefix = "[[JVWIDGET_";
    public const string MarkerSuffix = "]]";

    private static readonly Regex SentinelRegex = new Regex(
        @"contenteditable\s*=\s*(?:""\s*false\s*""|'\s*false\s*'|false)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MarkerRegex = new Regex(
        @"\[\[JVWIDGET_(?<n>\d{1,3})\]\]", RegexOptions.Compiled);

    private static readonly Regex MarkerShellRegex = new Regex(
        @"<(?<t>p|span|strong|em|b|i|li|h[1-6])\b[^>]*>\s*(?<m>\[\[JVWIDGET_\d{1,3}\]\])\s*</\k<t>\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> VoidTags = new HashSet<string>(StringComparer.Ordinal)
        { "input","br","img","hr","meta","link","source","col","area","base","embed","track","wbr" };

    public static readonly string[] KnownMetrics =
    {
        "docs_month", "hours_week", "hours_month", "rate_hour", "users",
        "cost_month", "cost_year", "saving_month", "saving_year", "net_month", "net_year",
        "revenue_year", "headcount", "people", "errors_month", "minutes_doc", "events_month",
        "price_month", "price_doc", "fee_once", "roi_months", "score",
        "workflow", "constraint", "leak", "gap", "target", "owner", "evidence",
        "area", "frequency", "slot", "valid_until",

        "saving_evidence", "adoption_workflow", "scope_target", "custom_gap", "terms_evidence",
        "defect_slot", "report_slot", "refund_workflow", "system_workflow", "recording_evidence",
    };

    public sealed class WidgetBag
    {
        public static readonly WidgetBag Empty = new WidgetBag(new List<string>(), 0);
        public IReadOnlyList<string> Blocks { get; }
        public int Malformed { get; }
        public int Count => Blocks.Count;
        public bool IsEmpty => Blocks.Count == 0;
        public WidgetBag(List<string> blocks, int malformed) { Blocks = blocks; Malformed = malformed; }
    }

    public sealed class RestoreReport
    {
        public int Restored, Missing, Duplicated, Unknown;
        public List<int> MissingIds { get; } = new List<int>();
        public bool Ok => Missing == 0 && Unknown == 0;
        public override string ToString()
        {
            var total = Restored + Missing;
            var s = $"{Restored}/{total} restored";
            if (Missing > 0) s += $", missing [{string.Join(",", MissingIds)}]";
            if (Duplicated > 0) s += $", {Duplicated}x duplicated";
            if (Unknown > 0) s += $", {Unknown}x invented marker";
            return s;
        }
    }

    private struct Tag { public int Start, End; public string Name; public bool IsClose, IsSelfClose; }

    private static List<Tag> ScanTags(string html)
    {
        var tags = new List<Tag>();
        int i = 0, len = html.Length;
        while (i < len)
        {
            int lt = html.IndexOf('<', i);
            if (lt < 0) break;
            if (lt + 1 >= len) break;

            if (html[lt + 1] == '!')
            {
                if (lt + 3 < len && html[lt + 2] == '-' && html[lt + 3] == '-')
                {
                    int e = html.IndexOf("-->", lt, StringComparison.Ordinal);
                    if (e < 0) break;
                    i = e + 3; continue;
                }
                int c = html.IndexOf('>', lt);
                if (c < 0) break;
                i = c + 1; continue;
            }

            bool isClose = html[lt + 1] == '/';
            int p = lt + (isClose ? 2 : 1), ns = p;
            while (p < len && char.IsLetterOrDigit(html[p])) p++;
            if (p == ns) { i = lt + 1; continue; }
            var name = html.Substring(ns, p - ns).ToLowerInvariant();

            char quote = '\0';
            int j = p;
            bool selfClose = false;
            for (; j < len; j++)
            {
                char ch = html[j];
                if (quote != '\0') { if (ch == quote) quote = '\0'; continue; }
                if (ch == '"' || ch == '\'') { quote = ch; continue; }
                if (ch == '>') { selfClose = j > 0 && html[j - 1] == '/'; break; }
            }
            if (j >= len) break;

            tags.Add(new Tag { Start = lt, End = j + 1, Name = name, IsClose = isClose, IsSelfClose = selfClose });
            i = j + 1;
        }
        return tags;
    }

    private static List<KeyValuePair<int, int>> FindBlocks(string html, out int malformed)
        => FindBlocks(html, SentinelRegex, out malformed);

    private static readonly Regex FixedTextRegex = new Regex(
        @"\bdata-fixed-field\s*=", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static List<KeyValuePair<int, int>> WidgetBlocks(string html, out int malformed)
    {
        var blocks = FindBlocks(html, out malformed);
        blocks.RemoveAll(b =>
        {
            var openEnd = html.IndexOf('>', b.Key);
            return openEnd > b.Key && FixedTextRegex.IsMatch(html.Substring(b.Key, openEnd - b.Key + 1));
        });
        return blocks;
    }

    internal static List<KeyValuePair<int, int>> FindBlocks(string html, Regex sentinel, out int malformed)
    {
        malformed = 0;
        var blocks = new List<KeyValuePair<int, int>>();
        var tags = ScanTags(html);
        int claimedTo = -1;

        for (int t = 0; t < tags.Count; t++)
        {
            var tag = tags[t];
            if (tag.IsClose || tag.IsSelfClose) continue;
            if (VoidTags.Contains(tag.Name)) continue;
            if (tag.Start < claimedTo) continue;
            if (!sentinel.IsMatch(html.Substring(tag.Start, tag.End - tag.Start))) continue;

            int depth = 1, end = -1;
            for (int u = t + 1; u < tags.Count; u++)
            {
                if (!string.Equals(tags[u].Name, tag.Name, StringComparison.Ordinal)) continue;
                if (tags[u].IsSelfClose) continue;
                if (tags[u].IsClose) { if (--depth == 0) { end = tags[u].End; break; } }
                else depth++;
            }
            if (end < 0) { malformed++; continue; }
            blocks.Add(new KeyValuePair<int, int>(tag.Start, end));
            claimedTo = end;
        }
        return blocks;
    }

    public static string Protect(string html, out WidgetBag bag)
    {
        var result = ProtectWith(html, SentinelRegex, MarkerPrefix, MarkerSuffix, out var kept, out var malformed);
        bag = new WidgetBag(kept, malformed);
        return result;
    }

    internal static string ProtectWith(string html, Regex sentinel, string markerPrefix, string markerSuffix,
        out List<string> kept, out int malformed)
    {
        kept = new List<string>();
        malformed = 0;
        if (string.IsNullOrEmpty(html) || !sentinel.IsMatch(html)) return html;

        var blocks = FindBlocks(html, sentinel, out malformed);
        if (blocks.Count == 0) return html;

        var sb = new StringBuilder(html.Length);
        int pos = 0;
        foreach (var b in blocks)
        {
            sb.Append(html, pos, b.Key - pos);
            kept.Add(html.Substring(b.Key, b.Value - b.Key));
            sb.Append(markerPrefix).Append(kept.Count).Append(markerSuffix);
            pos = b.Value;
        }
        sb.Append(html, pos, html.Length - pos);
        return sb.ToString();
    }

    public static string Restore(string html, WidgetBag bag, out RestoreReport report)
    {
        if (bag == null) { report = new RestoreReport(); return html; }
        return RestoreWith(html, bag.Blocks, MarkerRegex, MarkerShellRegex, out report);
    }

    internal static string RestoreWith(string html, IReadOnlyList<string> blocks,
        Regex markerRegex, Regex shellRegex, out RestoreReport report)
    {
        report = new RestoreReport();
        if (blocks == null || blocks.Count == 0) return html;
        if (string.IsNullOrEmpty(html))
        {
            report.Missing = blocks.Count;
            for (int n = 1; n <= blocks.Count; n++) report.MissingIds.Add(n);
            return html;
        }

        var work = shellRegex.Replace(html, m => m.Groups["m"].Value);

        var seen = new HashSet<int>();
        var localReport = report;
        var result = markerRegex.Replace(work, m =>
        {
            int n = int.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture);
            if (n < 1 || n > blocks.Count) { localReport.Unknown++; return string.Empty; }

            if (!seen.Add(n)) { localReport.Duplicated++; return string.Empty; }
            localReport.Restored++;
            return blocks[n - 1];
        });

        for (int n = 1; n <= blocks.Count; n++)
            if (!seen.Contains(n)) { report.Missing++; report.MissingIds.Add(n); }

        return result;
    }

    public static string DescribeBag(WidgetBag bag)
    {
        if (bag == null || bag.IsEmpty) return "";
        var sb = new StringBuilder();
        sb.AppendLine("Interactive blocks — rendered in code, DO NOT write their HTML:");
        for (int i = 0; i < bag.Count; i++)
        {
            var block = bag.Blocks[i];
            var label = FirstLabel(block);
            var ins = ReadInputValues(block).Keys.Select(MetricOf).ToArray();
            var outs = ReadOutputValues(block).Keys.Select(MetricOf).ToArray();
            sb.Append($"{MarkerPrefix}{i + 1}{MarkerSuffix}");
            if (!string.IsNullOrWhiteSpace(label)) sb.Append($" = \"{label}\"");
            if (ins.Length > 0) sb.Append($" (rep fills: {string.Join(", ", ins)}");
            if (outs.Length > 0) sb.Append(ins.Length > 0 ? $"; computed: {string.Join(", ", outs)}" : $" (computed: {string.Join(", ", outs)}");
            if (ins.Length > 0 || outs.Length > 0) sb.Append(")");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    public static string RetryReminder(WidgetBag bag)
    {
        if (bag == null || bag.IsEmpty) return "";
        var markers = string.Join(", ", Enumerable.Range(1, bag.Count).Select(n => $"{MarkerPrefix}{n}{MarkerSuffix}"));
        return "REMINDER — your previous answer dropped or altered an interactive block marker.\n"
             + $"The output MUST contain each of these markers exactly once, unchanged, in place: {markers}\n"
             + "They stand for interactive blocks re-attached in code. Never delete one, not even when you shorten the section around it.";
    }

    public static bool ContainsWidget(string html)
    {
        if (string.IsNullOrEmpty(html) || !SentinelRegex.IsMatch(html)) return false;
        return WidgetBlocks(html, out _).Count > 0;
    }

    public static string StripWidgets(string html)
    {
        if (string.IsNullOrEmpty(html) || !SentinelRegex.IsMatch(html)) return html;
        var blocks = WidgetBlocks(html, out _);
        if (blocks.Count == 0) return html;

        var sb = new StringBuilder(html.Length);
        int pos = 0;
        foreach (var b in blocks) { sb.Append(html, pos, b.Key - pos); pos = b.Value; }
        sb.Append(html, pos, html.Length - pos);
        return sb.ToString();
    }

    public static string Summarize(string html)
    {
        if (string.IsNullOrEmpty(html) || !SentinelRegex.IsMatch(html)) return html;
        var blocks = WidgetBlocks(html, out _);
        if (blocks.Count == 0) return html;

        var sb = new StringBuilder(html.Length);
        int pos = 0;
        foreach (var b in blocks)
        {
            sb.Append(html, pos, b.Key - pos);
            sb.Append(SummarizeBlock(html.Substring(b.Key, b.Value - b.Key)));
            pos = b.Value;
        }
        sb.Append(html, pos, html.Length - pos);
        return sb.ToString();
    }

    private static string SummarizeBlock(string block)
    {
        var label = FirstLabel(block);
        var ins = ReadInputValues(block);
        var outs = ReadOutputValues(block);

        var head = string.IsNullOrWhiteSpace(label) ? "Interactive block" : $"Interactive block \"{label}\"";

        if (ins.Count > 0 && ins.Values.All(v => string.IsNullOrWhiteSpace(v)))
            return $"<p>[{head} — the rep did not fill it in on the call]</p>";

        var reconstructed = new HashSet<string>(
            ReadFields(block).Where(f => f.FromTranscript && f.Filled).Select(f => f.Id),
            StringComparer.Ordinal);

        var parts = new List<string>();
        foreach (var kv in ins)
        {
            var value = string.IsNullOrWhiteSpace(kv.Value) ? "-" : kv.Value;
            parts.Add(reconstructed.Contains(kv.Key)
                ? $"{MetricOf(kv.Key)}={value} (from transcript)"
                : $"{MetricOf(kv.Key)}={value}");
        }
        foreach (var kv in outs) parts.Add($"{MetricOf(kv.Key)}={(string.IsNullOrWhiteSpace(kv.Value) ? "-" : kv.Value)}");

        if (parts.Count == 0)
            return $"<p>[{head} — not filled in]</p>";

        var origin = reconstructed.Count == 0
            ? "filled in on the call"
            : (reconstructed.Count == ins.Count(kv => !string.IsNullOrWhiteSpace(kv.Value))
                ? "the rep did not fill the block in, values recovered from the call transcript"
                : "filled in on the call, values marked \"from transcript\" recovered afterwards");

        return $"<p>[{head}, {origin}: {string.Join(", ", parts)}]</p>";
    }

    private static readonly Regex InputRegex = new Regex(
        @"<input\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AttrIdRegex = new Regex(
        @"\bid\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)')", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AttrValueRegex = new Regex(
        @"\bvalue\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)')", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static IReadOnlyDictionary<string, string> ReadInputValues(string html)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(html)) return result;

        foreach (Match m in InputRegex.Matches(html))
        {
            var tag = m.Value;
            var id = AttrIdRegex.Match(tag);
            if (!id.Success) continue;
            var val = AttrValueRegex.Match(tag);
            result[id.Groups["v"].Value] = val.Success ? val.Groups["v"].Value : "";
        }
        return result;
    }

    private static readonly Regex AttrTypeRegex = new Regex(
        @"\btype\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)')", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AttrPlaceholderRegex = new Regex(
        @"\bplaceholder\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)')", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public sealed class WidgetField
    {
        public string Id { get; }
        public string Metric { get; }
        public string Type { get; }
        public string Placeholder { get; }
        public string BlockLabel { get; }
        public string Value { get; }

        public bool FromTranscript { get; }
        public bool IsNumber => string.Equals(Type, "number", StringComparison.OrdinalIgnoreCase);
        public bool Filled => !string.IsNullOrWhiteSpace(Value);

        public WidgetField(string id, string type, string placeholder, string blockLabel, string value,
            bool fromTranscript = false)
        {
            Id = id; Type = type; Placeholder = placeholder; BlockLabel = blockLabel; Value = value;
            FromTranscript = fromTranscript;
            Metric = MetricOf(id);
        }
    }

    public const string ProvenanceAttribute = "data-jv-src";
    public const string ProvenanceTranscript = "transcript";

    private static readonly Regex AttrProvenanceRegex = new Regex(
        @"\bdata-jv-src\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)')", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static IReadOnlyList<WidgetField> ReadFields(string html)
    {
        var fields = new List<WidgetField>();
        if (string.IsNullOrEmpty(html) || !SentinelRegex.IsMatch(html)) return fields;

        foreach (var b in FindBlocks(html, out _))
        {
            var block = html.Substring(b.Key, b.Value - b.Key);
            var label = FirstLabel(block);

            foreach (Match m in InputRegex.Matches(block))
            {
                var tag = m.Value;
                var id = AttrIdRegex.Match(tag);
                if (!id.Success) continue;

                var type = AttrTypeRegex.Match(tag);
                var placeholder = AttrPlaceholderRegex.Match(tag);
                var value = AttrValueRegex.Match(tag);
                var provenance = AttrProvenanceRegex.Match(tag);

                fields.Add(new WidgetField(
                    id.Groups["v"].Value,
                    type.Success ? type.Groups["v"].Value : "text",
                    placeholder.Success ? placeholder.Groups["v"].Value : "",
                    label,
                    value.Success ? value.Groups["v"].Value : "",
                    provenance.Success && string.Equals(provenance.Groups["v"].Value, ProvenanceTranscript,
                        StringComparison.OrdinalIgnoreCase)));
            }
        }
        return fields;
    }

    public static string WriteInputValues(
        string html, IReadOnlyDictionary<string, string> byId, out int written, out int skipped)
    {
        written = 0;
        skipped = 0;
        if (string.IsNullOrEmpty(html) || byId == null || byId.Count == 0) return html;

        int wrote = 0, left = 0;

        var result = InputRegex.Replace(html, m =>
        {
            var tag = m.Value;
            var id = AttrIdRegex.Match(tag);
            if (!id.Success) return tag;

            if (!byId.TryGetValue(id.Groups["v"].Value, out var value) || string.IsNullOrWhiteSpace(value))
                return tag;

            var current = AttrValueRegex.Match(tag);
            if (!current.Success)
            {

                left++;
                return tag;
            }
            if (!string.IsNullOrWhiteSpace(current.Groups["v"].Value))
            {
                left++;
                return tag;
            }

            wrote++;
            var withValue = tag.Substring(0, current.Index)
                 + $"value=\"{EscapeAttribute(value)}\""
                 + tag.Substring(current.Index + current.Length);

            return AttrProvenanceRegex.IsMatch(withValue) ? withValue : StampProvenance(withValue);
        });

        written = wrote;
        skipped = left;
        return result;
    }

    public static string OverwriteInputValues(string html, IReadOnlyDictionary<string, string> byId)
    {
        if (string.IsNullOrEmpty(html) || byId == null || byId.Count == 0) return html;

        return InputRegex.Replace(html, m =>
        {
            var tag = m.Value;
            var id = AttrIdRegex.Match(tag);
            if (!id.Success) return tag;

            if (!byId.TryGetValue(id.Groups["v"].Value, out var value) || string.IsNullOrWhiteSpace(value))
                return tag;

            var current = AttrValueRegex.Match(tag);
            if (!current.Success)
                return tag;

            return tag.Substring(0, current.Index)
                 + $"value=\"{EscapeAttribute(value)}\""
                 + tag.Substring(current.Index + current.Length);
        });
    }

    private static string StampProvenance(string inputTag)
    {
        int end = inputTag.LastIndexOf('>');
        if (end < 0) return inputTag;

        int insertAt = end;
        if (end > 0 && inputTag[end - 1] == '/') insertAt = end - 1;

        return inputTag.Substring(0, insertAt).TrimEnd()
             + $" {ProvenanceAttribute}=\"{ProvenanceTranscript}\""
             + inputTag.Substring(insertAt);
    }

    private static string EscapeAttribute(string value)
        => (value ?? "").Replace("&", "&amp;").Replace("\"", "&quot;")
                        .Replace("<", "&lt;").Replace(">", "&gt;").Trim();

    private static readonly Regex OutputRegex = new Regex(
        @"<(?<t>strong|b|span|em)\b(?<attrs>[^>]*\bid\s*=[^>]*)>(?<text>.*?)</\k<t>\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    public static IReadOnlyDictionary<string, string> ReadOutputValues(string html)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(html)) return result;

        foreach (Match m in OutputRegex.Matches(html))
        {
            var id = AttrIdRegex.Match(m.Groups["attrs"].Value);
            if (!id.Success) continue;
            var text = Regex.Replace(m.Groups["text"].Value, "<[^>]+>", "").Trim();
            result[id.Groups["v"].Value] = text;
        }
        return result;
    }

    public static string MetricOf(string id)
    {
        if (string.IsNullOrEmpty(id)) return id;
        int i = id.IndexOf('_');
        return i > 0 && i < id.Length - 1 ? id.Substring(i + 1) : id;
    }

    public static IReadOnlyList<string> Validate(string html)
    {
        var problems = new List<string>();
        if (string.IsNullOrEmpty(html)) return problems;

        var blocks = WidgetBlocks(html, out int malformed);
        if (malformed > 0)
            problems.Add(Texts.Format(App.Translations.Activities.XInteractiveBlockWhoseWrapper, malformed));

        var allIds = new List<string>();

        var inputIds = new List<string>();
        var outputIds = new List<string>();

        foreach (var b in blocks)
        {
            var block = html.Substring(b.Key, b.Value - b.Key);
            var openTagEnd = block.IndexOf('>');
            var openTag = openTagEnd > 0 ? block.Substring(0, openTagEnd + 1) : block;

            if (!Regex.IsMatch(openTag, @"onkeydown\s*=", RegexOptions.IgnoreCase))
                problems.Add(App.Translations.Activities.InteractiveBlockSWrapperElement);

            if (!block.Contains("setAttribute('value'") && !block.Contains("setAttribute(\"value\""))
                problems.Add(App.Translations.Activities.HandlerDoesMirrorValueInto);

            foreach (Match m in Regex.Matches(block, @"\bon[a-z]+\s*=\s*""(?<h>[^""]*)""", RegexOptions.IgnoreCase))
            {
                var h = m.Groups["h"].Value;
                if (h.Contains("\"")) problems.Add(App.Translations.Activities.AttributeContainsDoubleQuoteAttribute);
                if (h.Contains("<") || h.Contains(">")) problems.Add(App.Translations.Activities.WidgetAttrAngle);
            }

            if (block.Contains("{{") || block.Contains("}}"))
                problems.Add(App.Translations.Activities.InteractiveBlockContainsTemplateserviceRender);

            foreach (Match m in InputRegex.Matches(block))
            {
                var tag = m.Value;
                var id = AttrIdRegex.Match(tag);
                if (!id.Success) { problems.Add(App.Translations.Activities.InputWithoutIdCanNeither); continue; }
                allIds.Add(id.Groups["v"].Value);
                inputIds.Add(id.Groups["v"].Value);
                if (!AttrValueRegex.Match(tag).Success)
                    problems.Add(Texts.Format(App.Translations.Activities.WidgetInputNoValue, id.Groups["v"].Value));
                if (!Regex.IsMatch(tag, @"onkeydown\s*=", RegexOptions.IgnoreCase))
                    problems.Add(Texts.Format(App.Translations.Activities.WidgetInputNoKeydown, id.Groups["v"].Value));
            }

            foreach (var kv in ReadOutputValues(block))
            {
                allIds.Add(kv.Key);
                outputIds.Add(kv.Key);
                if (string.IsNullOrWhiteSpace(kv.Value))
                    problems.Add(Texts.Format(App.Translations.Activities.WidgetOutputEmpty, kv.Key));
            }
        }

        foreach (var g in allIds.GroupBy(x => x).Where(g => g.Count() > 1))
            problems.Add(Texts.Format(App.Translations.Activities.WidgetIdTwice, g.Key, g.Count()));

        foreach (var id in allIds.Distinct())
        {
            var metric = MetricOf(id);
            if (!KnownMetrics.Contains(metric))
                problems.Add(Texts.Format(App.Translations.Activities.WidgetUnknownMetric, metric, id));
        }

        foreach (var bucket in new[]
                 {
                     new { Name = "input", Ids = inputIds },
                     new { Name = "output", Ids = outputIds },
                 })
        {
            foreach (var g in bucket.Ids.Distinct().GroupBy(MetricOf).Where(g => g.Count() > 1))
                problems.Add(Texts.Format(App.Translations.Activities.WidgetMetricShared, g.Key, g.Count(), bucket.Name, string.Join(", ", g)));
        }

        return problems;
    }

    private static readonly Regex LabelRegex = new Regex(
        @"<(?:span|div|p)\b[^>]*class\s*=\s*(?:""[^""]*\b(?:label|mini-label)\b[^""]*""|'[^']*\b(?:label|mini-label)\b[^']*')[^>]*>(?<text>.*?)</(?:span|div|p)\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static string FirstLabel(string block)
    {
        var m = LabelRegex.Match(block ?? "");
        if (!m.Success) return "";
        return Regex.Replace(m.Groups["text"].Value, "<[^>]+>", "").Trim();
    }
}
