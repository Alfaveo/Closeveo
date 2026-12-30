namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

public static class AiService
{

    internal static Func<string, string, string, string> RunOverride = null;

    public sealed class ModelSpec
    {
        public string Model { get; set; }
        public int MaxTokens { get; set; }
        public double? Temperature { get; set; }
        public string Thinking { get; set; }
        public string Source { get; set; }

        public ModelSpec Backup { get; set; }
    }

    private const int MaxBackupDepth = 2;

    internal static ModelSpec SpecFromModel(AIModel m, int depth = 0, HashSet<Guid> seen = null)
    {
        seen ??= new HashSet<Guid> { m.Id };
        var model = string.IsNullOrWhiteSpace(m.Model) ? null : m.Model.Trim();
        var spec = new ModelSpec
        {
            Model = model,
            MaxTokens = m.MaxTokens > int.MaxValue ? int.MaxValue : (int)m.MaxTokens,
            Temperature = m.Temperature > 0 ? (double?)m.Temperature : null,
            Thinking = NormalizeThinking(model, m.Thinking, m.Name),
            Source = m.Name,
        };

        var backup = m.BackupModel;
        if (backup == null || depth >= MaxBackupDepth)
            return spec;
        if (seen.Add(backup.Id))
            spec.Backup = SpecFromModel(backup, depth + 1, seen);
        else
            App.Log.Warning($"AiService: AI model '{m.Name}' has backup '{backup.Name}' which is already in the chain — ignored.");
        return spec;
    }

    public static AIModel SafeAiModel(PromptSetting setting)
    {
        try { return setting?.AIModel; }
        catch (NullReferenceException) { return null; }
    }

    public static ModelSpec ResolveSpec(PromptSetting setting)
    {
        if (setting == null)
            throw new BusinessException(App.Translations.AI.PromptConfiguredAiCall);
        var m = SafeAiModel(setting);
        if (m == null)
            throw AiAlerts.Mark(new BusinessException(Texts.Format(App.Translations.AI.PromptHasAiModelPick, setting.Name)), AiFaultKind.ModelNotFound);
        return SpecFromModel(m);
    }

    internal static Action<string> LogWarning = m => App.Log.Warning(m);

    internal static string NormalizeThinking(string model, string thinking, string modelName)
    {
        var t = (thinking ?? "").Trim().ToLowerInvariant();
        if (t.Length == 0)
            return null;

        var known = AiGatewayClient.ReasoningEfforts;
        if (Array.IndexOf(known, t) < 0)
        {

            LogWarning($"AiService: AI model '{modelName}' ({model ?? "-"}) has Thinking='{thinking}' — known values are "
                + $"{string.Join("|", known)}, using the model default.");
            return null;
        }

        if (AiGatewayClient.ProviderOf(model) == "gemini")
        {
            if (t == "none" || t == "minimal")
            {
                LogWarning($"AiService: AI model '{modelName}' ({model}) has Thinking='{t}' — Gemini cannot switch thinking off, using low.");
                return "low";
            }
            if (t == "xhigh" || t == "max")
            {
                LogWarning($"AiService: AI model '{modelName}' ({model}) has Thinking='{t}' — Gemini knows only low|high, using high.");
                return "high";
            }
        }
        return t;
    }

    public static string Describe(ModelSpec spec) =>
        spec == null
            ? "(no model spec)"
            : $"{spec.Model ?? "(no model)"} "
              + $"[maxTokens={(spec.MaxTokens > 0 ? spec.MaxTokens.ToString() : "default")}, "
              + $"temperature={(spec.Temperature.HasValue ? spec.Temperature.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "default")}, "
              + $"thinking={spec.Thinking ?? "default"}, source={spec.Source}"
              + (spec.Backup != null ? $", backup={spec.Backup.Source}" : "") + "]";

    public sealed class CallStats
    {
        public string Provider;
        public string Model;
        public string Thinking;
        public string EffectiveThinking;
        public string FinishReason;
        public long ElapsedMs;
        public long HttpMs;
        public int? InputTokens;
        public int? OutputTokens;
        public int? ReasoningTokens;
        public int Attempts = 1;
        public decimal? Cost;
        public string GatewayCallId;
    }

    internal static readonly System.Threading.AsyncLocal<CallStats> CurrentCall = new System.Threading.AsyncLocal<CallStats>();

    [ThreadStatic]
    public static CallStats LastCallStats;

    public static string Run(AppDatabase db, ModelSpec spec, string systemPrompt, string inputData)
    {
        if (string.IsNullOrWhiteSpace(systemPrompt))
            throw new BusinessException(App.Translations.AI.AiserviceSystemPromptEmpty);
        if (spec == null)
            throw new BusinessException(App.Translations.AI.AiserviceAiModelCall);

        var attempt = spec;
        while (true)
        {
            try
            {
                return RunOnce(db, attempt, systemPrompt, inputData);
            }
            catch (Exception ex) when (attempt.Backup != null && IsFallbackWorthy(ex))
            {
                App.Log.Warning($"AiService: {Describe(attempt)} failed ({ex.GetType().Name}: {OneLine(ex.Message)}) — "
                    + $"retrying once on the backup model {Describe(attempt.Backup)}.");
                attempt = attempt.Backup;
            }
        }
    }

    internal static bool IsFallbackWorthy(Exception ex)
    {
        if (ex is AggregateException agg && agg.InnerExceptions.Count > 0)
            ex = agg.InnerExceptions[0];
        return !(ex is ArgumentException);
    }

    private static string OneLine(string text, int max = 200)
    {
        var t = (text ?? "").Replace("\r", " ").Replace("\n", " ");
        return t.Length <= max ? t : t.Substring(0, max) + "...";
    }

    private static string RunOnce(AppDatabase db, ModelSpec spec, string systemPrompt, string inputData)
    {
        var model = spec.Model;

        var stats = new CallStats
        {
            Provider = AiGatewayClient.ProviderOf(model),
            Model = model,
            Thinking = spec.Thinking,
            EffectiveThinking = spec.Thinking,
        };
        CurrentCall.Value = stats;
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var aiLog = db.AILogSet.Add(new AILog
        {
            Name = inputData,
            Prompt = systemPrompt
        });

        try
        {
            string result;

            if (RunOverride != null)
            {
                result = RunOverride(AiGatewayClient.ModelOf(spec), systemPrompt, inputData);
            }
            else
            {

                result = AiGatewayClient.GenerateAsync(spec, systemPrompt, inputData).GetAwaiter().GetResult();
            }

            aiLog.Result = result;
            stats.ElapsedMs = watch.ElapsedMilliseconds;
            LastCallStats = stats;

            EngineQueue.RecordModelCall(db, stats, failed: false, error: null, context: AiAlerts.Context);
            return result;
        }
        catch (Exception ex)
        {
            stats.ElapsedMs = watch.ElapsedMilliseconds;
            LastCallStats = stats;
            EngineQueue.RecordModelCall(db, stats, failed: true, error: $"{ex.GetType().Name}: {ex.Message}", context: AiAlerts.Context);
            aiLog.Result = $"[FAILED] {ex.GetType().Name}: {ex.Message}";
            try
            {
                db.SaveChangesWithoutEventPropagation();
            }
            catch (Exception saveEx)
            {
                App.Log.Warning($"AiService: could not persist the failed AILog entry: {saveEx.Message}");
            }

            AiAlerts.Report(db, ex, model, Describe(spec));

            throw;
        }
    }

    public static string Run(AppDatabase db, PromptSetting setting, string inputData)
    {
        if (setting == null || string.IsNullOrWhiteSpace(setting.Prompt))
            throw new BusinessException(App.Translations.AI.PromptsettingPromptEmpty);

        using (AiCostLedger.Label(setting.Name))
            return Run(db, ResolveSpec(setting), setting.Prompt, inputData);
    }

    internal static Func<AiGatewayClient.ChatRequest, AiGatewayClient.ChatResult> TurnOverride = null;

    internal static AiGatewayClient.ChatRequest TurnRequest(ModelSpec spec, string systemPrompt, string input)
    {
        var model = AiGatewayClient.ModelOf(spec);
        return new AiGatewayClient.ChatRequest
        {
            Model = model,
            SystemPrompt = systemPrompt,
            UserContent = new[] { AiGatewayClient.ContentPart.FromText(string.IsNullOrWhiteSpace(input) ? "(no input)" : input) },
            MaxTokens = spec?.MaxTokens ?? 0,
            Temperature = spec?.Temperature,
            ReasoningEffort = spec?.Thinking,
            Tags = AiGatewayClient.Tags(spec?.Source, model, "tools"),
            ThrowOnTruncation = true,
        };
    }

    internal static AiGatewayClient.ChatResult RunTurn(AppDatabase db, ModelSpec spec, AiGatewayClient.ChatRequest request)
    {
        var stats = new CallStats
        {
            Provider = AiGatewayClient.ProviderOf(request.Model),
            Model = request.Model,
            Thinking = spec?.Thinking,
            EffectiveThinking = spec?.Thinking,
        };
        CurrentCall.Value = stats;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            AiGatewayClient.ChatResult result;
            if (TurnOverride != null)
            {
                result = TurnOverride(request);
                stats.InputTokens = result.InputTokens;
                stats.OutputTokens = result.OutputTokens;
                stats.Cost = result.Cost;
                stats.FinishReason = result.FinishReason;
            }
            else
                result = AiGatewayClient.ChatAsync(request).GetAwaiter().GetResult();

            stats.ElapsedMs = watch.ElapsedMilliseconds;
            LastCallStats = stats;
            EngineQueue.RecordModelCall(db, stats, failed: false, error: null, context: AiAlerts.Context);
            return result;
        }
        catch (Exception ex)
        {
            stats.ElapsedMs = watch.ElapsedMilliseconds;
            LastCallStats = stats;
            EngineQueue.RecordModelCall(db, stats, failed: true, error: $"{ex.GetType().Name}: {ex.Message}", context: AiAlerts.Context);
            AiAlerts.Report(db, ex, request.Model, Describe(spec));
            throw;
        }
    }

    public const string EditProtocolInstructions = @"OUTPUT FORMAT — STRICT. Follow this exactly.

You are given an HTML document and a note. Apply the task above by changing ONLY the
parts that need to change. Do NOT rewrite or return the whole document.

Return your answer as a sequence of edit blocks and NOTHING else. Each block uses these
markers, and each marker MUST be alone on its own line, starting at the beginning of the line:

@@@EDIT op=replace
@@@FIND
<verbatim snippet copied from the HTML>
@@@WITH
<new text>
@@@END

""op"" may be one of:
- replace      — replace the FIND snippet with the WITH text (this is the default).
- insertAfter  — keep the FIND snippet and add the WITH text right AFTER it.
- insertBefore — keep the FIND snippet and add the WITH text right BEFORE it.
You may write just ""@@@EDIT"" with no op; it defaults to replace.

Rules:
- The FIND body MUST be copied VERBATIM from the provided HTML — character for character,
  including exact whitespace, indentation, punctuation, tags and attributes. Do not reformat it.
- Include enough surrounding context in FIND so it appears EXACTLY ONCE in the document.
  If a short snippet (e.g. [Name]) occurs multiple times, extend FIND until it is unique.
- The FIND and WITH bodies may contain ANYTHING — quotes, angle brackets, multiple lines.
  Do NOT escape, quote, or wrap them. A body ends at the next @@@ marker line.
- PRESERVE FORMATTING. The result must stay valid, styled HTML. The WITH body MUST keep the
  same HTML tags, attributes, classes and structure as the FIND snippet — change ONLY the
  human-readable text inside the tags. Never replace formatted HTML with plain text, never
  drop or rename tags/classes, and never touch the <style> block or CSS.
- Use replace to change existing content; use insertAfter / insertBefore to ADD new blocks
  (e.g. a section summarising what to fix from the previous call). New blocks you insert must
  reuse the document's existing tags/classes so they render in the same style.
- Only produce blocks for things that genuinely change. If nothing changes, output nothing at all.

Output rules:
- Output ONLY the edit blocks above. No prose, no explanation, no markdown, no code fences.
- Do NOT output the full HTML document.";

    private static readonly Regex EditBlockRegex = new Regex(
        @"^@@@EDIT(?<op>[^\n]*)\r?\n@@@FIND\r?\n(?<find>.*?)\r?\n@@@WITH\r?\n(?<with>.*?)\r?\n@@@END",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.Compiled);

    private enum LocateResult { Found, NotFound, Ambiguous }

    private sealed class Edit
    {
        public string Op { get; set; }
        public string Find { get; set; }
        public string Replace { get; set; }
        public string Insert { get; set; }
    }

    public static string ApplyEditBlocks(string originalHtml, string aiResponse) =>
        ApplyEditBlocks(originalHtml, aiResponse, out _);

    public static string ApplyEditBlocks(string originalHtml, string aiResponse, out int unresolved)
    {
        unresolved = 0;
        if (string.IsNullOrEmpty(originalHtml) || string.IsNullOrWhiteSpace(aiResponse))
        {
            unresolved = 1;
            return originalHtml;
        }

        if (!ContainsEditBlocks(aiResponse))
        {
            App.Log.Warning("ApplyEditBlocks: response has no edit blocks; description left unchanged.");
            unresolved = 1;
            return originalHtml;
        }

        var edits = TryParseEdits(aiResponse);
        if (edits == null)
        {
            App.Log.Warning("ApplyEditBlocks: edit blocks present but none parsed; description left unchanged.");
            unresolved = 1;
            return originalHtml;
        }

        return ApplyEdits(originalHtml, edits, out unresolved);
    }

    private static List<Edit> TryParseEdits(string aiResponse)
    {
        if (string.IsNullOrWhiteSpace(aiResponse))
            return null;

        var text = StripCodeFences(aiResponse);
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var edits = new List<Edit>();
        foreach (Match m in EditBlockRegex.Matches(text))
        {
            var op = ParseOp(m.Groups["op"].Value);
            var find = m.Groups["find"].Value;
            var with = m.Groups["with"].Value;

            var edit = new Edit { Op = op, Find = find };
            if (op == "insertafter" || op == "insertbefore")
                edit.Insert = with;
            else
                edit.Replace = with;
            edits.Add(edit);
        }

        if (edits.Count == 0)
        {
            App.Log.Warning($"AiService.TryParseEdits: no edit blocks parsed; snippet={Snippet(text, 300)}");
            return null;
        }

        return edits;
    }

    private static string ParseOp(string opSegment)
    {
        if (string.IsNullOrWhiteSpace(opSegment))
            return "replace";

        var s = opSegment.Trim();
        int eq = s.IndexOf('=');
        if (eq >= 0)
            s = s.Substring(eq + 1);

        s = s.Trim().ToLowerInvariant();
        return s.Length == 0 ? "replace" : s;
    }

    private static string ApplyEdits(string html, List<Edit> edits, out int unresolved)
    {
        unresolved = 0;
        if (string.IsNullOrEmpty(html) || edits == null || edits.Count == 0)
        {
            unresolved = edits?.Count ?? 0;
            return html;
        }

        var current = html;
        int applied = 0;

        foreach (var edit in edits)
        {
            if (edit == null || string.IsNullOrEmpty(edit.Find))
            {
                App.Log.Warning("ApplyEdits: empty 'find', skipping.");
                unresolved++;
                continue;
            }

            var op = (edit.Op ?? "replace").Trim().ToLowerInvariant();

            var status = Locate(current, edit.Find, out int index, out int length);
            if (status == LocateResult.Ambiguous)
            {
                App.Log.Warning($"ApplyEdits: ambiguous anchor, skipping. find={Snippet(edit.Find, 120)}");
                unresolved++;
                continue;
            }
            if (status == LocateResult.NotFound)
            {
                App.Log.Warning($"ApplyEdits: anchor not found, skipping. find={Snippet(edit.Find, 120)}");
                unresolved++;
                continue;
            }

            switch (op)
            {
                case "replace":
                    {
                        var replace = edit.Replace ?? string.Empty;
                        var matched = current.Substring(index, length);
                        if (string.Equals(matched, replace, StringComparison.Ordinal))
                            break;
                        current = current.Remove(index, length).Insert(index, replace);
                        applied++;
                        break;
                    }
                case "insertafter":
                    {
                        var insert = edit.Insert ?? string.Empty;
                        if (insert.Length == 0) break;
                        current = current.Insert(index + length, insert);
                        applied++;
                        break;
                    }
                case "insertbefore":
                    {
                        var insert = edit.Insert ?? string.Empty;
                        if (insert.Length == 0) break;
                        current = current.Insert(index, insert);
                        applied++;
                        break;
                    }
                default:
                    App.Log.Warning($"ApplyEdits: unknown op '{edit.Op}', skipping. find={Snippet(edit.Find, 120)}");
                    unresolved++;
                    break;
            }
        }

        App.Log.Debug($"ApplyEdits: applied {applied}/{edits.Count} edits.");
        return applied == 0 ? html : current;
    }

    private static LocateResult Locate(string current, string find, out int index, out int length)
    {
        index = -1;
        length = 0;

        int first = current.IndexOf(find, StringComparison.Ordinal);
        if (first >= 0)
        {
            if (current.IndexOf(find, first + 1, StringComparison.Ordinal) >= 0)
                return LocateResult.Ambiguous;
            index = first;
            length = find.Length;
            return LocateResult.Found;
        }

        var hay = Normalize(current, out var starts, out var ends);
        var needle = Normalize(find, out _, out _);
        if (needle.Length == 0)
            return LocateResult.NotFound;

        int n = hay.IndexOf(needle, StringComparison.Ordinal);
        if (n < 0)
            return LocateResult.NotFound;
        if (hay.IndexOf(needle, n + 1, StringComparison.Ordinal) >= 0)
            return LocateResult.Ambiguous;

        index = starts[n];
        length = ends[n + needle.Length - 1] - index;
        return LocateResult.Found;
    }

    private static string Normalize(string s, out List<int> starts, out List<int> ends)
    {
        var sb = new StringBuilder(s.Length);
        starts = new List<int>(s.Length);
        ends = new List<int>(s.Length);
        if (string.IsNullOrEmpty(s))
            return string.Empty;

        int i = 0;
        while (i < s.Length)
        {
            char c = ReadLogicalChar(s, i, out int consumed, out bool isWs);
            if (isWs)
            {
                int runStart = i;
                i += consumed;
                while (i < s.Length)
                {
                    ReadLogicalChar(s, i, out int c2, out bool ws2);
                    if (!ws2) break;
                    i += c2;
                }
                sb.Append(' ');
                starts.Add(runStart);
                ends.Add(i);
            }
            else
            {
                sb.Append(c);
                starts.Add(i);
                ends.Add(i + consumed);
                i += consumed;
            }
        }
        return sb.ToString();
    }

    private static char ReadLogicalChar(string s, int i, out int consumed, out bool isWhitespace)
    {
        char c = s[i];
        consumed = 1;

        if (c == '&')
        {
            int semi = s.IndexOf(';', i + 1, Math.Min(10, s.Length - i - 1));
            if (semi > i)
            {
                var name = s.Substring(i + 1, semi - i - 1);
                if (TryDecodeEntity(name, out char decoded))
                {
                    consumed = semi - i + 1;
                    c = decoded;
                }
            }
        }

        c = FoldPunctuation(c);
        isWhitespace = char.IsWhiteSpace(c);
        return c;
    }

    private static bool TryDecodeEntity(string name, out char c)
    {
        switch (name)
        {
            case "nbsp": c = ' '; return true;
            case "lt": c = '<'; return true;
            case "gt": c = '>'; return true;
            case "amp": c = '&'; return true;
            case "quot": c = '"'; return true;
            case "apos": c = '\''; return true;
        }
        if (name.Length > 1 && name[0] == '#')
        {
            var digits = name[1] == 'x' || name[1] == 'X' ? name.Substring(2) : name.Substring(1);
            var style = name[1] == 'x' || name[1] == 'X'
                ? System.Globalization.NumberStyles.HexNumber
                : System.Globalization.NumberStyles.Integer;
            if (int.TryParse(digits, style, System.Globalization.CultureInfo.InvariantCulture, out int code)
                && code > 0 && code <= 0xFFFF)
            {
                c = (char)code;
                return true;
            }
        }
        c = '\0';
        return false;
    }

    private static char FoldPunctuation(char c)
    {
        switch (c)
        {
            case '“':
            case '”':
            case '„':
            case '‟':
            case '«':
            case '»':
            case '″':
                return '"';
            case '‘':
            case '’':
            case '‚':
            case '‛':
            case '′':
                return '\'';
            case '‐':
            case '‑':
            case '‒':
            case '–':
            case '—':
            case '―':
            case '−':
                return '-';
            default:
                return c;
        }
    }

    private static bool ContainsEditBlocks(string s) =>
        !string.IsNullOrEmpty(s) && s.IndexOf("@@@EDIT", StringComparison.Ordinal) >= 0;

    internal static bool IsTransientFailure(Exception ex)
    {
        for (var depth = 0; ex != null && depth < 6; depth++, ex = ex.InnerException)
        {
            if (ex is AggregateException agg && agg.InnerExceptions.Count > 0)
            {
                ex = agg.InnerExceptions[0];
                continue;
            }

            switch (ex)
            {
                case AiGatewayException g:
                    return AiGatewayClient.IsTransient(g.Kind);

                case System.Net.Sockets.SocketException:
                case System.IO.IOException:
                case TimeoutException:
                case OperationCanceledException:
                    return true;

                case System.Net.Http.HttpRequestException h:

                    return h.StatusCode == null || IsTransientStatus(h.StatusCode);

                case BusinessException:

                    return false;
            }
        }
        return false;
    }

    private static bool IsTransientStatus(System.Net.HttpStatusCode? status)
    {
        if (status == null)
            return false;
        var code = (int)status.Value;
        return code == 408 || code == 429 || code >= 500;
    }

    internal static string StripCodeFences(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return s;
        s = s.Trim();
        if (s.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNl = s.IndexOf('\n');
            var lastFence = s.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNl >= 0 && lastFence > firstNl)
                s = s.Substring(firstNl + 1, lastFence - firstNl - 1);
        }
        return s.Trim();
    }

    private static string Snippet(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length <= maxChars ? text : text.Substring(0, maxChars) + "...(truncated)";
    }
}
