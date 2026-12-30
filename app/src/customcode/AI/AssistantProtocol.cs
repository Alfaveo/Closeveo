namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static class AssistantProtocol
{
    public const string MessageMarker = "@@@MESSAGE";
    public const string EndMarker = "@@@END";

    public const int MaxActions = 3;

    public const int MaxCommitmentActions = 6;

    public const string CreateActivity = "create_activity";
    public const string CreateMeeting = "create_meeting";
    public const string CreateCall = "create_call";
    public const string CreateTask = "create_task";
    public const string CreateNote = "create_note";
    public const string Reschedule = "reschedule";

    public const string CreateDeal = "create_deal";

    internal static readonly string[] ActionTypes = { CreateActivity, CreateMeeting, CreateCall, CreateTask, CreateNote, Reschedule, CreateDeal };

    internal const string CommitmentsInstructions =
@"OUTPUT FORMAT - STRICT. Follow this exactly.

Your answer has two parts, in this order.

PART 1 - ALWAYS. A message for the sales rep:

@@@MESSAGE
<Markdown for the sales rep, in the language of the call>
@@@END

PART 2 - ZERO OR MORE action blocks. Each block is exactly:

@@@ACTION
{""type"": ""create_activity"", ""template"": ""<id from the activity catalog>"", ""after"": ""<activity id | $1 | null>"", ""name"": ""<optional>"", ""planned"": ""2026-10-14T10:00"", ""note"": ""<optional>"", ""reason"": ""<verbatim quote>""}
@@@END

High-confidence commitments with an explicit date/time (meetings, calls, reschedules, tasks) are created
directly; optional undated actions, documents and new deals become 1-click proposals on the call.

Allowed action types and their fields - nothing else exists:
- create_activity {template, after?, deal?, name?, planned?, note?, reason}
    A new activity from the ACTIVITY CATALOG. ""template"" is the catalog id (the first column).
    A catalog row of the kind ""document"" is a document template: with its id the action creates that
    DOCUMENT on the deal (an offer, a contract), as a draft the sales rep reads and confirms. A document
    is not an activity and has no date - leave ""planned"" out.
    ""after"" is the id of an existing activity or document of this deal the new one follows, or $n for
    the result of the n-th action of THIS answer (an e-mail that sends the document created by action 1
    has ""after"": ""$1""), or null. ""note"" is a short brief (for a document that accepts one) or a remark.
    ""deal"" is the deal the activity belongs to: omitted = this deal; $n = the deal created by the n-th
    action of THIS answer (a create_deal written BEFORE it); or the id of another OPEN deal of this
    customer from the PRODUCTS AND DEALS list.
- create_meeting {name, planned, duration?, note?, assignee?, deal?, reason}
    A real MEETING (calendar event, online demo/Teams/Zoom/Meet or in-person meeting) when no catalog
    ""meeting"" template fits. ""name"" is a clean customer-facing topic (e.g. ""Prototype demo (Teams)""),
    NEVER ""Send invitation for ..."" or ""Schedule meeting"". ""duration"" is optional minutes (default 30).
    ""note"" is optional short agenda/context. The CRM drafts the calendar invitation automatically.
- create_call {name, planned?, duration?, note?, assignee?, deal?, reason}
    A real PHONE CALL when a follow-up call was agreed and no catalog ""call"" template fits. ""duration"" is
    optional minutes (default 15). NEVER use create_task for a phone call.
- create_task {name, text, planned?, assignee?, deal?, reason}
    A task for a person - ONLY for genuine non-meeting, non-call work (e.g. prepare a calculation, ask a
    colleague, send credentials/files). NEVER use create_task for a meeting, demo, online call, sending a
    meeting invitation, or a follow-up phone call. ""assignee"" is a name from the USERS list; omitted = the
    sales rep. ""deal"" as for create_activity.
- create_note {name, text, reason}
    A note filed on the deal (a record, not work for anyone).
- reschedule {activity, planned, reason}
    A new date for an OPEN activity of this deal - a task, an e-mail, a call or a meeting (an id from the
    OPEN ACTIVITIES or the FOLLOW-UPS list). A follow-up of this call that already exists, with another date
    than the one agreed on the call, is moved this way - never created a second time.
- create_deal {product, name?, planned?, note?, reason}
    A NEW deal for ANOTHER product the customer wants: one product = one deal, so a second product is never
    an activity on this deal. ""product"" is an id from the PRODUCTS AND DEALS list (a specific product,
    never a family). The CRM creates the deal with the first step of its funnel; ""planned"" is the date
    agreed for that first call or meeting, when one was said. Never for the product of this deal, and never
    for a product this customer already has an open deal for - put the activity on that deal with ""deal""
    instead. Write create_deal BEFORE the actions that use its deal (""deal"": ""$1"").

Rules for actions:
- Act only on commitments made on the call: what the sales rep promised to send or do and what the
  customer explicitly asked for.
- MEETINGS & CALLS RULE (CRITICAL): Whenever the call agrees on a meeting, demo, prototype walkthrough,
  Teams/Zoom/Meet session, or ""sending an invitation for a meeting at a time"": ALWAYS create a MEETING
  (create_activity with a catalog meeting template if one fits, otherwise create_meeting) with that date/time.
  NEVER create a task like ""Send invitation for ..."" or ""Send invite for ..."". Similarly, for an agreed
  phone call, ALWAYS use a catalog call template or create_call, NEVER create_task.
- At most 6 actions. Never create what already exists - the lists of open and follow-up activities (and
  the documents created for this call) tell you; say in the message that it already exists instead (or
  reschedule it when the date differs).
- ""planned"" is ISO 8601 in local time: ""2026-10-14"" or ""2026-10-14T10:00"". Work it out from TODAY given
  in the input. Never a date in the past. When the date is not clear, leave ""planned"" out and say so.
- Every action carries ""reason"": the words that commit to it, quoted verbatim from the record of the call,
  with the timestamp when the transcript has one (""[18:30] Super, I will put it in for two o'clock.""); one
  sentence, at most 200 characters.
- When a commitment is unclear, say so in the message and create nothing for it.
- One JSON object per block, double quotes, no comments, no trailing text.

Every marker line (@@@MESSAGE, @@@ACTION, @@@END) stands alone on its own line, starting at the
beginning of the line. Write nothing outside these blocks: no preamble, no closing remark, no code fences
around the answer.";

    private static readonly Regex MessageLine = new Regex(
        @"^[ \t]*@@@MESSAGE[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex ActionLine = new Regex(
        @"^[ \t]*@@@ACTION[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex EndLine = new Regex(
        @"^[ \t]*@@@END[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.Compiled);

    internal static AssistantReply Parse(string raw, int maxActions = MaxActions)
    {
        try
        {
            return ParseCore(raw, maxActions);
        }
        catch (Exception)
        {
            return new AssistantReply { Message = (raw ?? string.Empty).Trim() };
        }
    }

    private static AssistantReply ParseCore(string raw, int maxActions)
    {
        var reply = new AssistantReply { Message = string.Empty };

        var text = HtmlUtils.StripCodeFences(raw ?? "");
        if (string.IsNullOrWhiteSpace(text))
            return reply;

        var message = MessageLine.Match(text);
        if (!message.Success)
        {
            reply.Message = text.Trim();
            return reply;
        }

        int bodyStart = message.Index + message.Length;
        var end = EndLine.Match(text, bodyStart);
        var firstAction = ActionLine.Match(text, bodyStart);

        int bodyEnd = text.Length;
        int restStart = text.Length;
        if (end.Success && (!firstAction.Success || end.Index < firstAction.Index))
        {
            bodyEnd = end.Index;
            restStart = end.Index + end.Length;
        }
        else if (firstAction.Success)
        {
            bodyEnd = firstAction.Index;
            restStart = firstAction.Index;
        }

        reply.Message = text.Substring(bodyStart, bodyEnd - bodyStart).Trim();

        var index = 0;
        var at = restStart;
        while (at < text.Length)
        {
            var action = ActionLine.Match(text, at);
            if (!action.Success)
                break;

            int from = action.Index + action.Length;
            var close = EndLine.Match(text, from);
            if (!close.Success)
            {
                reply.Truncated = true;
                break;
            }

            index++;
            var body = text.Substring(from, close.Index - from).Trim();
            at = close.Index + close.Length;

            if (index > maxActions)
            {
                reply.Rejected.Add($"Action {index}: more than {maxActions} actions in one answer - not done.");
                continue;
            }

            var request = ParseAction(body, index, out var error);
            if (request == null)
                reply.Rejected.Add($"Action {index}: {error}");
            else
                reply.Actions.Add(request);
        }

        return reply;
    }

    internal static ActionRequest ParseAction(string json, int index, out string error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "the action block is empty.";
            return null;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException ex)
        {
            error = $"not valid JSON ({ex.Message}).";
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "the action is not a JSON object.";
                return null;
            }

            var request = new ActionRequest
            {
                Index = index,
                RawJson = json,
                Type = (Str(root, "type") ?? "").Trim().ToLowerInvariant(),
                Template = Str(root, "template"),
                After = Str(root, "after"),
                Name = Str(root, "name"),
                Text = Str(root, "text"),
                Note = Str(root, "note"),
                Assignee = Str(root, "assignee"),
                Activity = Str(root, "activity"),
                PlannedRaw = Str(root, "planned"),
                Duration = Int(root, "duration"),
                Product = Str(root, "product"),
                Deal = Str(root, "deal"),
                Reason = Str(root, "reason"),
            };

            if (Array.IndexOf(ActionTypes, request.Type) < 0)
            {
                error = $"unknown action type '{request.Type}'.";
                return null;
            }

            if (request.PlannedRaw != null)
            {
                if (!TryParsePlanned(request.PlannedRaw, out var planned, out var hasTime))
                {
                    error = $"the date '{request.PlannedRaw}' is not ISO 8601 (yyyy-MM-dd or yyyy-MM-ddTHH:mm).";
                    return null;
                }
                request.Planned = planned;
                request.HasTime = hasTime;
            }

            return request;
        }
    }

    private static string Str(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
            return null;

        string text;
        switch (value.ValueKind)
        {
            case JsonValueKind.String: text = value.GetString(); break;
            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False: text = value.GetRawText(); break;
            default: return null;
        }

        text = text?.Trim();
        return string.IsNullOrEmpty(text) || text.Equals("null", StringComparison.OrdinalIgnoreCase) ? null : text;
    }

    private static int? Int(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n))
            return n > 0 ? Math.Min(480, Math.Max(5, n)) : null;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            return Math.Min(480, Math.Max(5, parsed));
        return null;
    }

    private static readonly string[] DateTimeFormats =
    {
        "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss",
    };

    internal static bool TryParsePlanned(string raw, out DateTime planned, out bool hasTime)
    {
        planned = default;
        hasTime = false;
        var text = (raw ?? "").Trim();

        if (DateTime.TryParseExact(text, DateTimeFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out planned))
        {
            hasTime = true;
            return true;
        }

        if (DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out planned))
            return true;

        return false;
    }
}

internal sealed class AssistantReply
{

    public string Message { get; set; }

    public List<ActionRequest> Actions { get; } = new List<ActionRequest>();

    public List<string> Rejected { get; } = new List<string>();

    public bool Truncated { get; set; }
}

internal sealed class ActionRequest
{

    public int Index { get; set; }
    public string Type { get; set; }
    public string Template { get; set; }
    public string After { get; set; }
    public string Name { get; set; }
    public string Text { get; set; }
    public string Note { get; set; }
    public string Assignee { get; set; }
    public string Activity { get; set; }
    public string PlannedRaw { get; set; }
    public DateTime? Planned { get; set; }
    public bool HasTime { get; set; }

    public int? Duration { get; set; }
    public string RawJson { get; set; }

    public string Product { get; set; }

    public string Deal { get; set; }

    public string Reason { get; set; }

    public override string ToString() => $"{Index}: {Type} {Template ?? Product ?? Name ?? Activity}";
}
