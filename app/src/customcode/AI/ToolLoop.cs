namespace Closeveo;

using System.Diagnostics;
using System.Text.Json;
using System.Threading;

public interface ITool
{

    string Name { get; }

    string Description { get; }

    string ParametersSchema { get; }

    ToolResult Execute(ToolContext context, JsonElement arguments);
}

public sealed class ToolResult
{
    public string Json;
    public bool IsError;

    public List<string> Sources = new List<string>();

    public ToolResult WithSources(IEnumerable<string> sources)
    {
        foreach (var s in sources ?? Enumerable.Empty<string>())
            if (!string.IsNullOrWhiteSpace(s) && !Sources.Contains(s))
                Sources.Add(s);
        return this;
    }

    private static readonly JsonSerializerOptions Options = new JsonSerializerOptions
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static ToolResult Ok(object value) => new ToolResult { Json = JsonSerializer.Serialize(value, Options) };
    public static ToolResult Error(string message) =>
        new ToolResult { Json = JsonSerializer.Serialize(new { error = message }, Options), IsError = true };
}

public sealed class ToolContext
{
    public AppDatabase Db;
    public ToolBudget Budget;
    public CancellationToken Cancel;

    public Dictionary<string, string> Facts = new Dictionary<string, string>();

    public List<string> PersonNames = new List<string>();
}

public sealed class ToolBudget
{
    public int MaxTurns = 8;
    public TimeSpan MaxDuration = TimeSpan.FromMinutes(4);

    public int MaxResultChars = 150_000;

    public int MaxResultCharsEach = 20_000;

    public Dictionary<string, int> MaxCallsPerTool = new Dictionary<string, int>(StringComparer.Ordinal);

    public int MaxErrorStreak = 3;
}

public sealed class ToolLoopResult
{
    public string Text = "";
    public string Model;
    public int Turns;
    public int ToolCalls;
    public decimal? Cost;
    public long InputTokens;
    public long OutputTokens;

    public string StoppedBy;
    public List<ToolTraceEntry> Trace = new List<ToolTraceEntry>();
    public Dictionary<string, int> CallsPerTool = new Dictionary<string, int>(StringComparer.Ordinal);

    public List<string> Sources = new List<string>();
}

public sealed class ToolTraceEntry
{
    public int Turn;
    public string Tool;
    public string Arguments;
    public int ResultChars;
    public bool Error;

    public string Note;
    public long Ms;
}

public static class ToolLoop
{
    public const string ToolChoiceAuto = "auto";
    public const string ToolChoiceNone = "none";

    public static ToolLoopResult Run(AppDatabase db, AiService.ModelSpec spec, string systemPrompt, string input,
        IReadOnlyList<ITool> tools, ToolBudget budget = null, ToolContext context = null, CancellationToken cancel = default)
    {
        if (string.IsNullOrWhiteSpace(systemPrompt))
            throw new BusinessException(App.Translations.AI.ToolloopSystemPromptEmpty);
        if (spec == null)
            throw new BusinessException(App.Translations.AI.ToolloopAiModelCall);
        budget ??= new ToolBudget();
        tools ??= Array.Empty<ITool>();
        context ??= new ToolContext();
        context.Db ??= db;
        context.Budget = budget;
        context.Cancel = cancel;

        var byName = new Dictionary<string, ITool>(StringComparer.Ordinal);
        foreach (var t in tools)
            byName[t.Name] = t;
        var toolJson = tools.Select(ToolDefinition).ToList();

        var result = new ToolLoopResult();
        var history = new List<JsonElement>();
        var cache = new Dictionary<string, ToolResult>(StringComparer.Ordinal);
        var watch = Stopwatch.StartNew();
        var resultChars = 0;
        var errorStreak = 0;
        var attempt = spec;

        var aiLog = db?.AILogSet.Add(new AILog { Name = input, Prompt = systemPrompt });

        try
        {
            for (var turn = 1; ; turn++)
            {
                cancel.ThrowIfCancellationRequested();

                string stop = null;
                if (turn >= budget.MaxTurns) stop = $"turns ({budget.MaxTurns})";
                else if (watch.Elapsed >= budget.MaxDuration) stop = $"time ({budget.MaxDuration.TotalMinutes:0} min)";
                else if (resultChars >= budget.MaxResultChars) stop = $"tool results ({budget.MaxResultChars} chars)";
                else if (errorStreak >= budget.MaxErrorStreak) stop = $"{errorStreak} failed tool calls in a row";
                var final = stop != null || toolJson.Count == 0;
                if (stop != null)
                    result.StoppedBy ??= stop;

                var request = AiService.TurnRequest(attempt, systemPrompt, input);
                request.History = history;
                if (toolJson.Count > 0)
                {

                    request.Tools = toolJson;
                    request.ToolChoice = final ? ToolChoiceNone : ToolChoiceAuto;
                }

                AiGatewayClient.ChatResult answer;
                try
                {
                    answer = AiService.RunTurn(db, attempt, request);
                }
                catch (Exception ex) when (result.ToolCalls == 0 && attempt.Backup != null && AiService.IsFallbackWorthy(ex))
                {

                    App.Log.Warning($"ToolLoop: {AiService.Describe(attempt)} failed ({ex.Message}) - retrying on the backup model {AiService.Describe(attempt.Backup)}.");
                    attempt = attempt.Backup;
                    turn--;
                    continue;
                }

                result.Turns = turn;
                result.Model = answer.Model;
                result.InputTokens += answer.InputTokens ?? 0;
                result.OutputTokens += answer.OutputTokens ?? 0;
                if (answer.Cost.HasValue)
                    result.Cost = (result.Cost ?? 0) + answer.Cost.Value;

                if (AiGatewayClient.IsRefusal(answer))
                    throw new BusinessException(Texts.Format(App.Translations.AI.ModelDeclined, answer.FinishReason ?? "n/a", answer.Model));

                if (answer.ToolCalls.Count == 0 || final)
                {

                    result.Text = answer.Text ?? "";
                    if (string.IsNullOrWhiteSpace(result.Text))
                        throw new BusinessException(final && answer.ToolCalls.Count > 0
                            ? Texts.Format(App.Translations.AI.ToolsKeptAsking, result.StoppedBy, answer.Model)
                            : Texts.Format(App.Translations.AI.AnswerNone, answer.FinishReason ?? "n/a", answer.Model));
                    break;
                }

                if (answer.AssistantMessage == null)
                    throw new BusinessException(Texts.Format(App.Translations.AI.ModelAskedToolsButGateway, answer.Model));
                history.Add(answer.AssistantMessage.Value);

                foreach (var call in answer.ToolCalls)
                {
                    var t0 = watch.ElapsedMilliseconds;
                    var executed = Execute(call, byName, budget, context, result, cache);
                    var content = executed.Json ?? "";
                    if (content.Length > budget.MaxResultCharsEach)
                        executed = ToolResult.Error($"the result has {content.Length} characters, the limit is {budget.MaxResultCharsEach}");
                    content = executed.Json;
                    if (!executed.IsError)
                        foreach (var s in executed.Sources)
                            if (!result.Sources.Contains(s))
                                result.Sources.Add(s);
                    resultChars += content.Length;
                    errorStreak = executed.IsError ? errorStreak + 1 : 0;
                    result.ToolCalls++;
                    result.Trace.Add(new ToolTraceEntry
                    {
                        Turn = turn,
                        Tool = call.Name,
                        Arguments = Shorten(call.Arguments, 300),
                        ResultChars = content.Length,
                        Error = executed.IsError,
                        Ms = watch.ElapsedMilliseconds - t0,
                        Note = executed.IsError ? Shorten(content, 300) : null,
                    });
                    history.Add(ToolMessage(call.Id, content));
                }
            }

            if (aiLog != null)
                aiLog.Result = result.Text + "\n\n[tools] " + TraceLine(result);
            App.Log.Info($"ToolLoop: {result.Turns} turn(s), {result.ToolCalls} tool call(s), model={result.Model}, "
                + $"cost={(result.Cost.HasValue ? result.Cost.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "n/a")}, "
                + $"{watch.ElapsedMilliseconds} ms" + (result.StoppedBy != null ? $", tools taken away by {result.StoppedBy}" : ""));
            return result;
        }
        catch (Exception ex)
        {
            if (aiLog != null)
            {
                aiLog.Result = $"[FAILED] {ex.GetType().Name}: {ex.Message}\n\n[tools] {TraceLine(result)}";
                try { db.SaveChangesWithoutEventPropagation(); }
                catch (Exception saveEx) { App.Log.Warning($"ToolLoop: could not persist the failed AILog entry: {saveEx.Message}"); }
            }
            throw;
        }
    }

    private static ToolResult Execute(AiGatewayClient.ToolCall call, Dictionary<string, ITool> byName, ToolBudget budget,
        ToolContext context, ToolLoopResult result, Dictionary<string, ToolResult> cache)
    {
        if (string.IsNullOrEmpty(call.Name) || !byName.TryGetValue(call.Name, out var tool))
            return ToolResult.Error($"unknown tool '{call.Name}'");

        var key = call.Name + "\n" + call.Arguments;
        if (cache.TryGetValue(key, out var cached))
            return cached;

        result.CallsPerTool.TryGetValue(call.Name, out var used);
        if (budget.MaxCallsPerTool.TryGetValue(call.Name, out var max) && used >= max)
            return ToolResult.Error($"budget_exhausted: {call.Name} may be called {max} times in one run");
        result.CallsPerTool[call.Name] = used + 1;

        JsonElement args;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Arguments) ? "{}" : call.Arguments);
            args = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return ToolResult.Error("the arguments are not valid JSON");
        }

        ToolResult executed;
        try
        {
            executed = tool.Execute(context, args) ?? ToolResult.Error("the tool returned nothing");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {

            App.Log.Warning($"ToolLoop: tool {call.Name} threw {ex.GetType().Name}: {ex.Message}");
            executed = ToolResult.Error($"{call.Name} failed: {ex.Message}");
        }
        cache[key] = executed;
        return executed;
    }

    internal static JsonElement ToolDefinition(ITool tool)
    {
        using var schema = JsonDocument.Parse(string.IsNullOrWhiteSpace(tool.ParametersSchema)
            ? "{\"type\":\"object\",\"properties\":{}}" : tool.ParametersSchema);
        var definition = new Dictionary<string, object>
        {
            ["type"] = "function",
            ["function"] = new Dictionary<string, object>
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description ?? "",
                ["parameters"] = schema.RootElement.Clone(),
            },
        };
        return JsonSerializer.SerializeToElement(definition);
    }

    internal static JsonElement ToolMessage(string callId, string content) =>
        JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["role"] = "tool",
            ["tool_call_id"] = callId ?? "",
            ["content"] = content ?? "",
        });

    internal static string TraceLine(ToolLoopResult r) =>
        string.Join("; ", r.Trace.Select(t => $"t{t.Turn} {t.Tool}({t.Arguments}) {(t.Error ? "ERROR " : "")}{t.ResultChars} ch {t.Ms} ms"));

    private static string Shorten(string s, int max) => s == null ? "" : s.Length <= max ? s : s.Substring(0, max) + "...";
}
