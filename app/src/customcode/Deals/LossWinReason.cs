namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public static class LossWinReason
{

    internal const string ReasonUndetermined = "[NEURCENO]";

    private const string ReasonUndeterminedCzech = "[NEURČENO]";

    private static bool IsUndetermined(string reason) =>
        string.IsNullOrWhiteSpace(reason)
        || reason.StartsWith(ReasonUndetermined, StringComparison.OrdinalIgnoreCase)
        || reason.StartsWith(ReasonUndeterminedCzech, StringComparison.OrdinalIgnoreCase);

    private const string ReasonSectionMarker = "===REASON===";

    private const string TaskSectionMarker = "===TASK===";

    private static readonly string LossWinOutputContract =
$@"OUTPUT FORMAT — STRICT. Return exactly these two sections, in this order, and nothing else:

{ReasonSectionMarker}
One single line: a category in square brackets, one uppercase word, then one sentence.
Example: [PRICE] The customer compared us with iDoklad and the per-user price decided it.
When the evidence does not clearly support a conclusion, the line is exactly: {ReasonUndetermined}

{TaskSectionMarker}
An HTML fragment for the rep, with the content the task above asks for: <h2>, <h3>, <p>, <ul>, <li>,
<strong>, <em> and <blockquote> only. No <style>, no inline style=""..."" attributes, no <div>/<span> —
the CRM stylesheet handles presentation.";

    public static bool GenerateLossWinReason(AppDatabase db, Activity activity)
    {
        if (activity == null)
            return false;

        if (ActivityUtils.SkipBecauseCancelled(activity, "GenerateLossWinReason"))
            return false;

        var prev = activity.PreviousActivity;
        var deal = activity.Deal;
        if (deal == null)
        {
            App.Log.Debug($"GenerateLossWinReason: activity '{activity.Name}' has no deal, nothing to record");
            return false;
        }
        var subject = $"deal '{deal.Name}'";

        bool decidedByActivity = prev?.ActivityState == ActivityState.WON
                              || prev?.ActivityState == ActivityState.LOST;
        bool decidedByDeal = deal.DealStage == DealStage._7WON || deal.DealStage == DealStage._9LOST;

        var decidedByRule = RuleDecision(prev);

        if (!decidedByActivity && !decidedByDeal && decidedByRule == null)
        {
            App.Log.Info($"GenerateLossWinReason: {subject} is not decided (phase {deal.DealStage?.Code ?? "-"}, "
                + $"source activity {(prev == null ? "none" : $"'{prev.Name}' state {prev.ActivityState?.Code ?? "-"}")}) "
                + $"— '{activity.Name}' is not a loss/win task, leaving its description alone.");
            return false;
        }

        if (prev != null && ActivityStatus.IsAwaitingEvaluation(db, prev))
        {
            activity.WaitingForPreviousActivity = true;
            db.SaveChanges();
            App.Log.Debug($"GenerateLossWinReason: deferring '{activity.Name}' — waiting for '{prev.Name}' to be evaluated");
            return false;
        }

        bool isWin = prev?.ActivityState == ActivityState.WON
            || (prev?.ActivityState != ActivityState.LOST
                && (decidedByRule == DealStage._7WON || (decidedByRule == null && deal.DealStage == DealStage._7WON)));

        var activities = DealEvidence.ActivitiesOf(db, deal, includeSystemSteps: true);

        var sb = new StringBuilder();
        sb.Append($"Deal: {deal.Name}\n");
        sb.Append($"Product: {deal.Product?.Name ?? "-"}\n");
        sb.Append($"Outcome: {(isWin ? "WON" : "LOST")}\n");
        sb.Append("Where the reason is kept: the deal (Reason for loss / win)\n\n");
        sb.Append($"Deal description:\n{deal.Description}\n\n");

        bool hasEvidence = false;

        var history = activities.Where(a => a != activity).ToList();
        if (history.Count > 0)
        {
            sb.Append("History (every activity, oldest first):\n");
            foreach (var a in history)
                sb.Append($"- {(a.PlannedTo ?? a.DateCreated):yyyy-MM-dd} {a.Type?.Code}: {a.Name} (state {a.ActivityState?.Code ?? "-"})\n");

            var unanswered = history.Count(a => a.ActivityState == ActivityState.NORESPONSE
                && (a.Type == ActivityType.PhoneCall || a.Type == ActivityType.Meeting));
            var mailsSent = history.Count(a => a.Type == ActivityType.OutgoingEmail && a.ActivityState == ActivityState.SEND);
            sb.Append($"Counts: {unanswered} unanswered calls or meetings (NORESPONSE), {mailsSent} e-mails sent.\n");
            sb.Append('\n');
        }
        if (history.Any(a => a.ActivityState == ActivityState.NORESPONSE))
            hasEvidence = true;

        foreach (var a in history)
        {

            var block = new StringBuilder();
            var blockEvidence = ActivityEvidence.CallEvidence(db, a);
            if (!string.IsNullOrWhiteSpace(blockEvidence))
                block.Append($"Transcript:\n{blockEvidence}\n");
            var blockSummary = ActivityEvidence.SummaryOf(db, a);
            if (!string.IsNullOrWhiteSpace(blockSummary))
                block.Append($"Summary:\n{blockSummary}\n");
            var blockAssessment = ActivityEvidence.AssessmentOf(db, a);
            if (!string.IsNullOrWhiteSpace(blockAssessment))
                block.Append($"Assessment:\n{blockAssessment}\n");

            if (block.Length == 0)
                continue;

            hasEvidence = true;
            sb.Append($"--- Activity: {a.Name} ({a.Type?.Code}, {a.PlannedTo:yyyy-MM-dd}, state {a.ActivityState?.Code})\n");
            sb.Append(block);
            sb.Append('\n');
        }

        var document = ScriptPersonalization.LatestUsableDocument(db, deal, "GenerateLossWinReason");
        if (document != null)
            sb.Append($"Offer / Proposal:\n{WidgetGuard.Summarize(document.Body)}\n\n");

        if (!hasEvidence)
        {
            activity.WaitingForPreviousActivity = false;
            db.SaveChanges();
            App.Log.Info($"GenerateLossWinReason: {subject} has no recorded evidence; leaving '{activity.Name}' as a manual form and ReasonForLossOrWin empty");
            return false;
        }

        try
        {
            ActivityAi.RunAiTracked(db, activity, () =>
            {
                var raw = ActivityAi.RunPrompt(
                    db,
                    PromptLookup.Live(activity?.DefaultActivity?.InputPrompt),
                    sb.ToString(),
                    LossWinOutputContract,
                    $"the {(isWin ? "win" : "loss")} reason of '{activity.DefaultActivity?.Name ?? activity.Name}' (the template's Input Prompt)");

                var (reason, task) = SplitLossWinOutput(raw);
                var determined = !IsUndetermined(reason);

                if (!string.IsNullOrWhiteSpace(task))
                    activity.Description = (determined ? ReasonLineHtml(reason) : "") + task;

                if (!determined)
                {

                    App.Log.Info($"GenerateLossWinReason: evidence on {subject} was inconclusive, no reason recorded");
                }
                else
                {
                    deal.ReasonForLossOrWin = reason;
                    App.Log.Info($"GenerateLossWinReason: deal '{deal.Name}' → {reason}");
                }

                activity.WaitingForPreviousActivity = false;
                db.SaveChanges();
            });
            return true;
        }
        catch (Exception ex)
        {
            App.Log.Error($"GenerateLossWinReason failed for '{activity.Name}'; leaving the manual form", ex);

            if (ex is BusinessException)
            {
                activity.ErrorMessage = ex.Message;
                try { db.SaveChangesWithoutEventPropagation(); }
                catch (Exception saveEx) { App.Log.Warning($"GenerateLossWinReason: could not save the error on '{activity.Name}': {saveEx.Message}"); }
            }
            return false;
        }
    }

    internal static DealStage RuleDecision(Activity source)
    {
        if (source?.DefaultActivity == null || source.ActivityState == null)
            return null;
        try
        {
            var stage = source.DefaultActivity.ActivityRules?
                .FirstOrDefault(r => r.ActivityState == source.ActivityState)?.MoveToNextStage;
            return stage == DealStage._7WON || stage == DealStage._9LOST ? stage : null;
        }
        catch (Exception ex)
        {
            App.Log.Warning($"LossWinReason.RuleDecision: the rules of '{source.Name}' could not be read — {ex.Message}");
            return null;
        }
    }

    internal const string ReasonLineClass = "crm-loss-win-reason";

    internal static string ReasonLineHtml(string reason) =>
        $"<p class=\"{ReasonLineClass}\"><strong>{EscapeHtml(reason.Trim())}</strong></p>\n";

    private static string EscapeHtml(string text) =>
        text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private static (string Reason, string Task) SplitLossWinOutput(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return ("", "");

        var reasonIndex = raw.IndexOf(ReasonSectionMarker, StringComparison.OrdinalIgnoreCase);
        var taskIndex = raw.IndexOf(TaskSectionMarker, StringComparison.OrdinalIgnoreCase);

        if (reasonIndex < 0 || taskIndex < reasonIndex)
        {
            App.Log.Warning("SplitLossWinOutput: AI output did not follow the two-section contract; treating the reason as undetermined");
            return ("", taskIndex >= 0 ? raw.Substring(taskIndex + TaskSectionMarker.Length).Trim() : "");
        }

        var reason = raw
            .Substring(reasonIndex + ReasonSectionMarker.Length, taskIndex - reasonIndex - ReasonSectionMarker.Length)
            .Trim();

        var firstLine = reason.Split('\n').FirstOrDefault()?.Trim() ?? "";

        var task = raw.Substring(taskIndex + TaskSectionMarker.Length).Trim();

        return (firstLine, task);
    }
}
