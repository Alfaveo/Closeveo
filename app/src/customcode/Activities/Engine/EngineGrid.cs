namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

public static class EngineGrid
{

    public static List<EngineRun> Runs(AppDatabase db, List<EngineViewUtils.RunRow> rows)
    {
        var ids = rows.Select(r => r.Id).ToList();
        return ids.Count == 0 ? new List<EngineRun>() : db.EngineRunSet.Where(r => ids.Contains(r.Id)).ToList();
    }

    public static int Order(List<EngineViewUtils.RunRow> rows, EngineRun run) => rows.FindIndex(r => r.Id == run.Id);

    private static EngineViewUtils.RunRow Row(List<EngineViewUtils.RunRow> rows, EngineRun run)
        => rows.Find(r => r.Id == run.Id) ?? new EngineViewUtils.RunRow { Id = run.Id, State = run.State ?? "", RunAt = run.RunAt };

    public static string Name(EngineRun run) => run.Activity == null ? Join(run.Name, Detail(run)) : run.Name;

    public static string Detail(EngineRun run) => Shorten(run.Detail, 80);

    public static string Note(EngineRun run) => Shorten(!string.IsNullOrWhiteSpace(run.Error) ? run.Error : run.Reason, 220);

    public static bool Stale(List<EngineViewUtils.RunRow> rows, EngineRun run) => Row(rows, run).Stale;

    public static string Status(List<EngineViewUtils.RunRow> rows, EngineRun run)
    {
        var r = Row(rows, run);
        var t = App.Translations.EnginePage;
        var now = DateTime.Now;
        switch (r.State)
        {
            case EngineQueue.Running:
                return Join(Texts.Format(t.RunningFor, EngineViewUtils.Describe(now - (r.StartedAt ?? r.RunAt))),
                    r.Attempts > 1 ? Texts.Format(t.Attempt, r.Attempts) : "",
                    r.Stale ? t.Stale : "");
            case EngineQueue.Queued:
                return r.Deferred
                    ? Join(Texts.Format(t.DueIn, EngineViewUtils.Describe(r.RunAt - now), $"{r.RunAt:HH:mm:ss}"),
                        r.Attempts > 0 ? Texts.Format(t.AfterAttempts, r.Attempts) : "")
                    : Texts.Format(t.QueuedFor, EngineViewUtils.Describe(now - r.RunAt));
            case EngineQueue.Waiting:
                return Texts.Format(t.WaitingSince, $"{r.FinishedAt ?? r.StartedAt ?? r.RunAt:d.M. HH:mm}");
            default:
                return Join(
                    r.FinishedAt.HasValue ? $"{r.FinishedAt.Value:d.M. HH:mm:ss}" : "",
                    r.State == EngineQueue.Failed ? t.Failed : r.State.ToLowerInvariant(),
                    r.Retried ? t.Retried : "",
                    !r.RetryDueAt.HasValue ? "" : r.RetryDueAt.Value > now ? Texts.Format(t.RetryDue, $"{r.RetryDueAt.Value:HH:mm}") : t.RetryNextTick,
                    r.DurationMs > 0 ? Duration(r.DurationMs) : "",
                    r.Model,
                    r.InputTokens > 0 || r.OutputTokens > 0 ? $"{r.InputTokens}/{r.OutputTokens} tok" : "");
        }
    }

    public static Activity Blocker(List<EngineViewUtils.RunRow> rows, EngineRun run)
        => string.IsNullOrEmpty(Row(rows, run).WaitsOnUrl) ? null : run.Activity?.PreviousActivity;

    public static string BlockerText(List<EngineViewUtils.RunRow> rows, EngineRun run)
    {
        var r = Row(rows, run);
        return string.IsNullOrWhiteSpace(r.WaitsOnName) ? "" : Join(Shorten(r.WaitsOnName, 80), r.WaitsOnState,
            r.WaitsOnPlanned.HasValue ? Texts.Format(App.Translations.EnginePage.PlannedOn, $"{r.WaitsOnPlanned.Value:d. M. yyyy}") : "");
    }

    public static string Stuck(List<EngineViewUtils.RunRow> rows, EngineRun run)
    {
        var r = Row(rows, run);
        return Join(Blocker(rows, run) == null ? BlockerText(rows, run) : "",
            r.WaitsOnFinished ? App.Translations.EnginePage.PillSourceFinished : "",
            r.ActivityFinished ? App.Translations.EnginePage.PillActivityFinished : "");
    }

    public static List<WebhookHistory> Webhooks(AppDatabase db, IEnumerable<Guid> rows)
    {
        var ids = rows.ToList();
        return ids.Count == 0 ? new List<WebhookHistory>() : db.WebhookHistorySet.Where(w => ids.Contains(w.Id)).ToList();
    }

    public static EngineViewUtils.WebhookSource Source(EngineViewUtils.Model m, WebhookHistory call)
        => m.WebhookSources.Find(s => s.RowId == call.Id) ?? new EngineViewUtils.WebhookSource { Source = call.Source ?? "" };

    public static string WebhookName(WebhookHistory call)
        => Shorten(string.IsNullOrWhiteSpace(call.Name) ? call.EventType : call.Name, 60);

    public static string WebhookState(WebhookHistory call) => Shorten(call.State, 60);

    public static string Ago(DateTime when) => Texts.Format(App.Translations.EnginePage.Ago, EngineViewUtils.Describe(DateTime.Now - when));

    public static List<MailQueue> Mail(AppDatabase db, EngineViewUtils.Model m)
    {
        var ids = m.Mail;
        return ids.Count == 0 ? new List<MailQueue>() : db.MailQueueSet.Where(x => ids.Contains(x.Id)).ToList();
    }

    public static List<OutlookSubscription> Subscriptions(AppDatabase db, EngineViewUtils.Model m)
    {
        var ids = m.Subscriptions.Select(s => s.Id).ToList();
        return ids.Count == 0 ? new List<OutlookSubscription>() : db.OutlookSubscriptionSet.Where(x => ids.Contains(x.Id)).ToList();
    }

    public static string SubscriptionWarning(EngineViewUtils.Model m, OutlookSubscription subscription)
        => m.Subscriptions.Find(s => s.Id == subscription.Id)?.Warning ?? "";

    public static string Time(DateTime? at) => at.HasValue ? at.Value.ToString("d.M. HH:mm", CultureInfo.InvariantCulture) : "";

    public static string Subtitle(EngineViewUtils.Model m)
        => !m.Allowed ? "" : Join($"{m.ComputedAt:dddd d.M.yyyy HH:mm:ss}",
            m.Running.Count + m.QueuedDue + m.Waiting.Count + m.WillRetry.Count + m.NeedsPerson.Count + m.WebhooksInFlight.Count + m.MailQueued + m.MailSending == 0
                ? App.Translations.EnginePage.Idle : "");

    public static string Title(string name, int count) => $"{name} ({count})";

    internal static string Join(params string[] parts) => ActivityUi.Join(parts);

    internal static string Duration(long ms)
    {
        if (ms < 1000) return $"{ms} ms";
        if (ms < 90_000) return $"{ms / 1000.0:0.#} s";
        return $"{ms / 60000.0:0.#} min";
    }

    internal static string Shorten(string text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var single = text.Replace("\r", " ").Replace("\n", " ").Trim();
        while (single.Contains("  ")) single = single.Replace("  ", " ");
        return single.Length <= max ? single : single.Substring(0, max - 3) + "...";
    }
}
