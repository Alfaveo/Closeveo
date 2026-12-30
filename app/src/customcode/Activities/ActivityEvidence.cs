namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public static class ActivityEvidence
{
    internal const string SalesNotesMarker = "data-evidence=\"sales-notes\"";

    private const string SalesNotesHeading = "<h2 " + SalesNotesMarker + ">Sales Notes</h2>";

    private static readonly Regex SalesNotesHeadingRegex = new Regex(
        @"<h[1-3][^>]*>\s*(sales\s+notes|z[áa]pis)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool IsSalesNotes(string transcript)
    {
        if (string.IsNullOrWhiteSpace(transcript))
            return false;
        if (transcript.IndexOf(SalesNotesMarker, StringComparison.OrdinalIgnoreCase) >= 0)
            return true;

        var head = transcript.Length > 300 ? transcript.Substring(0, 300) : transcript;
        return SalesNotesHeadingRegex.IsMatch(head);
    }

    internal static string EvidenceNoticeForText(AppDatabase db, string evidence)
    {
        if (!IsSalesNotes(evidence))
            return null;

        var notice = SystemTexts.Get(db, DefaultPromptFor.NOTES_EVIDENCE);
        return string.IsNullOrWhiteSpace(notice) ? null : notice;
    }

    internal const string KeptNotesMarker = "data-evidence=\"rep-notes-kept\"";

    private const string KeptNotesHeading =
        "<h2 " + KeptNotesMarker + ">Seller's notes (kept alongside the transcript)</h2>";

    private static readonly Regex NotesHeadingAnywhereRegex = new Regex(
        @"<h[1-3][^>]*>\s*(sales\s+notes|z[áa]pis)[^<]*</h[1-3]>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static string AsSalesNotesDocument(Activity activity, string notes) =>
        HtmlUtils.AsActivityDocument(activity, SalesNotesHeading + (notes ?? ""));

    internal static string MergeTranscriptWithExistingEvidence(string existing, string transcript)
    {
        if (string.IsNullOrWhiteSpace(transcript))
            return existing;

        if (string.IsNullOrWhiteSpace(existing))
            return transcript;

        if (IsSalesNotes(existing))
            return transcript + KeptNotesHeading + AsKeptNotes(existing);

        var kept = KeptNotesOf(existing);
        return kept == null ? transcript : transcript + kept;
    }

    internal static string MergeNotesIntoEvidence(string existing, string notesDocument)
    {
        if (string.IsNullOrWhiteSpace(existing) || IsSalesNotes(existing))
            return notesDocument;

        var kept = KeptNotesOf(existing);
        var transcript = kept == null ? existing : existing.Substring(0, existing.Length - kept.Length);
        return transcript + KeptNotesHeading + AsKeptNotes(notesDocument);
    }

    private static string AsKeptNotes(string notesDocument) =>
        NotesHeadingAnywhereRegex.Replace(notesDocument ?? "", "")
            .Replace(SalesNotesMarker, KeptNotesMarker, StringComparison.OrdinalIgnoreCase);

    private static string KeptNotesOf(string evidence)
    {
        var at = (evidence ?? "").IndexOf(KeptNotesHeading, StringComparison.Ordinal);
        return at < 0 ? null : evidence.Substring(at);
    }

    internal static string PlainText(string html) => string.Join("\n", TextBlocks(html));

    internal static string GetDescriptionBaseline(Activity a) => a?.DescriptionBaseline;

    internal static void SetDescriptionBaseline(Activity a, string html)
    {
        if (a != null)
            a.DescriptionBaseline = html ?? "";
    }

    private static bool LooksLikeScript(string html) =>
        !string.IsNullOrWhiteSpace(html)
        && (html.IndexOf("discovery-doc", StringComparison.OrdinalIgnoreCase) >= 0
            || html.IndexOf("class=\"say\"", StringComparison.OrdinalIgnoreCase) >= 0
            || html.IndexOf("class=\"rep-note\"", StringComparison.OrdinalIgnoreCase) >= 0
            || html.IndexOf("data-fixed-field", StringComparison.OrdinalIgnoreCase) >= 0
            || WidgetGuard.ContainsWidget(html));

    private static readonly Regex BlockSplitRegex = new Regex(
        @"</(?:p|li|h[1-6]|div|td|tr|blockquote)\s*>|<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TagRegex = new Regex("<[^>]*>", RegexOptions.Compiled);

    private static readonly Regex PlaceholderRegex = new Regex(
        @"^\[.*\]$|^\[?(doplnit|fill in|vyplnit)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static List<string> TextBlocks(string html)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(html))
            return result;

        foreach (var chunk in BlockSplitRegex.Split(html))
        {

            var text = System.Net.WebUtility.HtmlDecode(TagRegex.Replace(chunk ?? "", " "));
            text = Regex.Replace(text, @"\s+", " ").Trim();

            if (text.Length < 3)
                continue;
            if (PlaceholderRegex.IsMatch(text))
                continue;

            result.Add(text);
        }

        return result;
    }

    internal static int CountBlocksNotIn(string html, string reference)
    {
        var known = new HashSet<string>(
            TextBlocks(WidgetGuard.StripWidgets(reference ?? "")).Select(u => u.ToLowerInvariant()));
        return TextBlocks(WidgetGuard.StripWidgets(html ?? "")).Count(u => !known.Contains(u.ToLowerInvariant()));
    }

    internal static string ExtractRepAdditions(Activity activity, out string refusal)
    {
        refusal = null;
        var description = activity?.Description;
        var current = WidgetGuard.StripWidgets(description);

        if (TextBlocks(current).Count == 0 && CapturedNumbers(activity).Count == 0)
        {
            refusal = App.Translations.Calls.NotesEmpty;
            return null;
        }

        var baseline = GetDescriptionBaseline(activity);
        var isScript = LooksLikeScript(description);

        List<string> units;
        if (string.IsNullOrWhiteSpace(baseline))
        {
            if (isScript)
            {
                refusal = App.Translations.Calls.NotesStillScript;
                return null;
            }
            units = TextBlocks(current);
        }
        else
        {
            var before = new HashSet<string>(
                TextBlocks(WidgetGuard.StripWidgets(baseline)).Select(u => u.ToLowerInvariant()));
            units = TextBlocks(current).Where(u => !before.Contains(u.ToLowerInvariant())).ToList();
        }

        var numbers = CapturedNumbers(activity);

        if (units.Count == 0 && numbers.Count == 0)
        {
            refusal = App.Translations.Calls.NotesNone;
            return null;
        }

        var sb = new StringBuilder();
        foreach (var u in units)
            sb.Append("<p>").Append(DocumentPriceRenderer.Escape(u)).Append("</p>");

        if (numbers.Count > 0)
        {
            sb.Append("<p><strong>Numbers captured on the call</strong></p><ul>");
            foreach (var n in numbers)
                sb.Append("<li>").Append(DocumentPriceRenderer.Escape(n)).Append("</li>");
            sb.Append("</ul>");
        }

        return sb.ToString();
    }

    private static List<string> CapturedNumbers(Activity activity)
    {
        var result = new List<string>();
        var payload = activity?.ApiPayload;
        if (string.IsNullOrWhiteSpace(payload))
            return result;

        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return result;

            foreach (var property in document.RootElement.EnumerateObject())
            {
                var value = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString()
                    : property.Value.ToString();
                if (string.IsNullOrWhiteSpace(value))
                    continue;
                result.Add($"{property.Name}: {value.Trim()}");
            }
        }
        catch (Exception ex)
        {
            App.Log.Warning($"CapturedNumbers: failed to read the ApiPayload of activity '{activity?.Name}' ({ex.Message}).");
        }

        return result;
    }

    public static void PromoteDescriptionToEvidence(AppDatabase db, Activity activity)
    {
        if (activity == null)
            return;

        var result = CallEvidenceRunner.ProcessNotes(db, activity);
        if (result.Outcome == CallEvidenceRunner.Outcome.Failed)
            App.Log.Warning($"PromoteDescriptionToEvidence: '{activity.Name}' — {result.Message}");
    }

    internal static string CallEvidence(AppDatabase db, Activity call)
    {
        var output = call?.AudioTranscript;
        return string.IsNullOrWhiteSpace(output) ? null : output;
    }

    internal static bool HasCallEvidence(AppDatabase db, Activity call) =>
        !string.IsNullOrWhiteSpace(CallEvidence(db, call));

    internal static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AppDatabase,
        System.Collections.Concurrent.ConcurrentDictionary<Guid, Guid?>> AssessmentChildMemo = new();

    internal static Activity FindAssessmentChild(AppDatabase db, Activity call)
    {
        if (call == null)
            return null;

        var memo = AssessmentChildMemo.GetOrCreateValue(db);
        if (memo.TryGetValue(call.Id, out var childId))
            return childId.HasValue
                ? db.ActivitySet.FirstOrDefault(a => a.Id == childId.Value)
                : null;

        var found = db.ActivitySet
            .Where(a => a.PreviousActivity == call && a.ActivityState != ActivityState.CANCEL)
            .ToList()
            .FirstOrDefault(a => StepRunner.IsAssessmentStep(a?.DefaultActivity));
        memo[call.Id] = found?.Id;
        return found;
    }

    internal static string AssessmentOf(AppDatabase db, Activity call)
    {
        if (call == null)
            return null;

        var output = FindAssessmentChild(db, call)?.ActivitySummary;
        return string.IsNullOrWhiteSpace(output) ? null : output;
    }

    internal static string SummaryOf(AppDatabase db, Activity call)
    {
        var own = call?.ActivitySummary;
        return string.IsNullOrWhiteSpace(own) ? null : own;
    }

    internal static bool AwaitsNewRecording(AppDatabase db, Activity call) =>
        call != null
        && (call.Type == ActivityType.PhoneCall || call.Type == ActivityType.Meeting)
        && (call.ActivityState == ActivityState.NORESPONSE
            || (call.ActivityState == ActivityState.NEW && call.PreviousActivityState == ActivityState.NORESPONSE));

    internal static void VoidEvidenceOnNoResponse(AppDatabase db, Activity call)
    {
        if (!CallEvidenceRunner.IsCall(call))
            return;

        call.PreviousActivityState = ActivityState.NORESPONSE;
        call.VoipCallId = "";
        call.SipInCallId = "";
        call.SipOutCallId = "";
        call.ErrorMessage = "";

        var cleared = new List<string>();
        CallEvidenceRunner.VoidEvidence(call, cleared);

        var frontier = new List<Activity> { call };
        for (var depth = 0; depth < 8 && frontier.Count > 0; depth++)
        {
            var next = new List<Activity>();
            foreach (var parent in frontier)
                next.AddRange(ActivityChain.ChildStepsOf(db, parent));
            foreach (var step in next)
                ClearStepOutput(step, cleared);
            frontier = next;
        }

        ActivityChain.ForgetStepChildren(db, call);
        db.SaveChangesWithoutEventPropagation();

        App.Log.Info($"VoidEvidenceOnNoResponse: '{call.Name}' — provider ids dropped, marked as awaiting a new recording"
            + (cleared.Count > 0 ? $"; evidence cleared on: {string.Join(", ", cleared)}" : "; no evidence to clear"));
    }

    private static void ClearStepOutput(Activity step, List<string> cleared)
    {
        if (string.IsNullOrWhiteSpace(step.ActivitySummary) && string.IsNullOrWhiteSpace(step.ApiPayload)
            && string.IsNullOrWhiteSpace(step.ErrorMessage))
            return;

        step.ActivitySummary = "";
        step.ApiPayload = "";
        step.ErrorMessage = "";
        step.WaitingForPreviousActivity = false;
        cleared.Add(step.Name);
    }

    internal static bool HasAnyRecording(AppDatabase db, Activity call) =>
        call?.AudioRecording?.HasAnyRevision() == true;

    internal static Activity FindPreviousActivityWithTranscript(AppDatabase db, Activity activity)
    {
        var dealId = activity.Deal?.Id;
        var contactId = activity.Contact?.Id ?? activity.Deal?.Contact?.Id;

        if (!dealId.HasValue && !contactId.HasValue)
            return null;

        return db.ActivitySet
            .Where(a => a.Id != activity.Id
                && a.ActivityState != ActivityState.CANCEL
                && a.AudioTranscript != null && a.AudioTranscript != ""
                && (
                    (dealId.HasValue && a.Deal != null && a.Deal.Id == dealId.Value)
                    || (contactId.HasValue && a.Contact != null && a.Contact.Id == contactId.Value)
                ))
            .OrderByDescending(a => a.PlannedTo)
            .FirstOrDefault();
    }
}
