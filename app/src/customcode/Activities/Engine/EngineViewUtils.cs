namespace Closeveo;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

public static class EngineViewUtils
{

    public const int RecentHours = 24;

    public const int FailedDays = 7;

    public const int WebhookHours = 24;

    public const int SubscriptionWarnHours = 36;

    public const int MaxRows = 40;

    public sealed class RunRow
    {
        public Guid Id;
        public string Kind = "";
        public string Name = "";
        public string Detail = "";
        public string State = "";
        public string Reason = "";
        public string Error = "";
        public string Model = "";
        public string ActivityUrl = "";
        public DateTime RunAt;
        public DateTime? StartedAt;
        public DateTime? FinishedAt;
        public long Attempts;
        public long DurationMs;
        public long InputTokens;
        public long OutputTokens;

        public bool Stale;

        public bool Deferred;

        public bool Retried;

        public DateTime? RetryDueAt;

        public string WaitsOnName = "";
        public string WaitsOnUrl = "";

        public string WaitsOnState = "";
        public DateTime? WaitsOnPlanned;

        public bool WaitsOnFinished;

        public bool ActivityFinished;
    }

    public sealed class ScheduleRow
    {
        public string Name = "";
        public string Cadence = "";
        public bool Scheduled = true;
        public DateTime? NextRun;
        public RunRow Last;

        public string Warning = "";
    }

    public sealed class WebhookSource
    {

        public Guid RowId;
        public string Source = "";
        public int Total;
        public int InFlight;
        public int Errors;
    }

    public sealed class SubscriptionRow
    {
        public Guid Id;
        public string Warning = "";
    }

    public sealed class Model
    {
        public DateTime ComputedAt;
        public bool Allowed = true;

        public List<RunRow> Running = new List<RunRow>();
        public List<RunRow> Queued = new List<RunRow>();
        public List<RunRow> Waiting = new List<RunRow>();

        public List<RunRow> WillRetry = new List<RunRow>();

        public List<RunRow> NeedsPerson = new List<RunRow>();
        public List<RunRow> Recent = new List<RunRow>();
        public List<ScheduleRow> Schedule = new List<ScheduleRow>();
        public List<WebhookSource> WebhookSources = new List<WebhookSource>();

        public List<Guid> WebhooksInFlight = new List<Guid>();
        public List<Guid> WebhookErrors = new List<Guid>();
        public int MailQueued;
        public int MailSending;
        public int MailFailed;
        public int MailSentToday;

        public List<Guid> Mail = new List<Guid>();
        public List<SubscriptionRow> Subscriptions = new List<SubscriptionRow>();
        public List<RunRow> CalendarOpen = new List<RunRow>();

        public string WebhookError = "";
        public string MailError = "";
        public string CalendarError = "";
        public string ErpError = "";

        public ErpStatus.Snapshot Erp;

        public List<IntegrationRow> Integrations = new List<IntegrationRow>();
        public string IntegrationsError = "";

        public int QueuedDue => Queued.Count(r => !r.Deferred);
        public int QueuedDeferred => Queued.Count(r => r.Deferred);
    }

    private sealed class Slot
    {
        public readonly object Gate = new object();
        public DateTime At;
        public Model Value;
    }

    private static readonly ConcurrentDictionary<string, Slot> Cache = new ConcurrentDictionary<string, Slot>();

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AppDatabase, ConcurrentDictionary<string, (Model Value, DateTime At)>> OfRequest
        = new System.Runtime.CompilerServices.ConditionalWeakTable<AppDatabase, ConcurrentDictionary<string, (Model Value, DateTime At)>>();

    private static readonly TimeSpan Keep = TimeSpan.FromSeconds(5);

    public static Model Of(AppDatabase db, IBusinessContext ctx)
    {
        var user = (ctx?.User?.Id.ToString() ?? "") + "|" + CultureInfo.CurrentUICulture.Name;
        var memo = OfRequest.GetOrCreateValue(db);
        if (memo.TryGetValue(user, out var hit) && DateTime.UtcNow - hit.At < Keep)
            return hit.Value;

        var slot = Cache.GetOrAdd(user + "|" + (TenantContext.Current(db, ctx)?.Id.ToString() ?? ""), _ => new Slot());
        Model model;
        lock (slot.Gate)
        {
            if (slot.Value == null || DateTime.UtcNow - slot.At > Keep)
            {
                slot.Value = Compute(db, ctx);
                slot.At = DateTime.UtcNow;
            }
            model = slot.Value;
        }
        memo[user] = (model, DateTime.UtcNow);
        if (Cache.Count > 200)
            foreach (var kv in Cache)
                if (kv.Value.Value != null && DateTime.UtcNow - kv.Value.At > Keep)
                    Cache.TryRemove(kv.Key, out _);
        return model;
    }

    public static Model Compute(AppDatabase db, IBusinessContext ctx)
    {
        var now = DateTime.Now;
        var model = new Model { ComputedAt = now };

        if (ctx?.User == null || !Access.CanManageConfig(ctx, db))
        {
            model.Allowed = false;
            return model;
        }

        var open = db.EngineRunSet
            .Where(r => r.State == EngineQueue.Running || r.State == EngineQueue.Queued || r.State == EngineQueue.Waiting)
            .ToList();

        var recentFrom = now.AddHours(-RecentHours);
        var recent = db.EngineRunSet
            .Where(r => (r.State == EngineQueue.Done || r.State == EngineQueue.Failed || r.State == EngineQueue.Cancelled)
                        && r.FinishedAt != null && r.FinishedAt >= recentFrom)
            .ToList();

        var failedFrom = now.AddDays(-FailedDays);
        var failed = db.EngineRunSet
            .Where(r => r.State == EngineQueue.Failed && r.Kind != EngineQueue.KindScheduled
                        && r.FinishedAt != null && r.FinishedAt >= failedFrom)
            .ToList();

        var scheduledFrom = now.AddDays(-2);
        var scheduled = db.EngineRunSet
            .Where(r => r.Kind == EngineQueue.KindScheduled && r.DateCreated >= scheduledFrom)
            .ToList();

        var all = open.Concat(recent).Concat(failed).GroupBy(r => r.Id).Select(g => g.First()).ToList();

        foreach (var r in open.OrderBy(r => r.StartedAt ?? r.RunAt))
        {
            var row = ToRow(r, now, withLink: true);
            if (r.State == EngineQueue.Running) model.Running.Add(row);
            else if (r.State == EngineQueue.Waiting) model.Waiting.Add(row);
            else model.Queued.Add(row);
        }
        model.Queued = model.Queued.OrderBy(r => r.RunAt).ToList();

        foreach (var f in failed.OrderByDescending(r => r.FinishedAt))
        {
            var row = ToRow(f, now, withLink: true);

            var since = f.FinishedAt ?? f.DateCreated;
            var later = all.Where(o => o.Id != f.Id && o.Kind == f.Kind && o.Name == f.Name && o.Detail == f.Detail
                                       && o.DateCreated >= since).ToList();
            var activity = SafeActivity(f);
            if (later.Count > 0)
            {
                var mine = activity?.Id;
                row.Retried = later.Any(o => SafeActivityId(o) == mine);
            }
            if (row.Retried)
                continue;

            if (f.Kind == EngineQueue.KindDocument ? EngineQueue.RetryPending(f, f.Document, now) : EngineQueue.RetryPending(f, activity, now))
            {
                row.RetryDueAt = EngineQueue.RetryDueAt(f);
                if (model.WillRetry.Count < MaxRows)
                    model.WillRetry.Add(row);
            }
            else if (model.NeedsPerson.Count < MaxRows)
                model.NeedsPerson.Add(row);
        }

        model.Recent = recent
            .Where(r => r.Kind != EngineQueue.KindScheduled)
            .OrderByDescending(r => r.FinishedAt)
            .Take(MaxRows)
            .Select(r => ToRow(r, now, withLink: false))
            .ToList();

        var lastByName = scheduled
            .GroupBy(r => r.Name)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.StartedAt ?? r.DateCreated).First());
        foreach (var spec in EngineSchedule.All)
        {
            var row = new ScheduleRow { Name = spec.Name, Cadence = CadenceLabel(spec), Scheduled = spec.Scheduled };
            if (lastByName.TryGetValue(spec.Name, out var last))
                row.Last = ToRow(last, now, withLink: false);
            row.NextRun = spec.Job == null ? spec.NextRun(now) : NextAgentJobRun(spec.Job, row.Last, now);
            row.Warning = ScheduleWarning(spec, row.Last, now);
            model.Schedule.Add(row);
        }

        var webhookFrom = now.AddHours(-WebhookHours);
        var webhooks = new List<WebhookHistory>();
        try
        {
            webhooks = db.WebhookHistorySet.Where(w => w.DateCreated >= webhookFrom).ToList();
        }
        catch (Exception ex)
        {
            model.WebhookError = Texts.Format(App.Translations.EnginePage.ErrWebhooks, ex.Message);
            App.Log.Warning($"EngineViewUtils: {model.WebhookError}");
        }
        foreach (var g in webhooks.GroupBy(w => w.Source ?? "").OrderBy(g => g.Key))
        {
            model.WebhookSources.Add(new WebhookSource
            {
                RowId = g.First().Id,
                Source = g.Key,
                Total = g.Count(),
                InFlight = g.Count(w => IsInFlight(w.State)),
                Errors = g.Count(w => IsError(w.State)),
            });
        }
        model.WebhooksInFlight = webhooks.Where(w => IsInFlight(w.State)).OrderBy(w => w.DateCreated).Take(MaxRows).Select(w => w.Id).ToList();
        model.WebhookErrors = webhooks.Where(w => IsError(w.State)).OrderByDescending(w => w.DateCreated).Take(10).Select(w => w.Id).ToList();

        try
        {
            var mail = db.MailQueueSet
                .Where(m => m.MailQueueState == MailQueueState.QUEUED || m.MailQueueState == MailQueueState.SENDING || m.MailQueueState == MailQueueState.FAILED)
                .ToList();
            model.MailQueued = mail.Count(m => m.MailQueueState == MailQueueState.QUEUED);
            model.MailSending = mail.Count(m => m.MailQueueState == MailQueueState.SENDING);
            model.MailFailed = mail.Count(m => m.MailQueueState == MailQueueState.FAILED);
            var today = now.Date;
            model.MailSentToday = db.MailQueueSet.Count(m => m.MailQueueState == MailQueueState.SENT && m.SentAt != null && m.SentAt >= today);
            model.Mail = mail.OrderBy(m => m.ScheduledFor).Take(MaxRows).Select(m => m.Id).ToList();
        }
        catch (Exception ex)
        {
            model.MailError = Texts.Format(App.Translations.EnginePage.ErrMail, ex.Message);
            App.Log.Warning($"EngineViewUtils: {model.MailError}");
        }

        try
        {
            var warnBefore = now.AddHours(SubscriptionWarnHours);
            foreach (var s in db.OutlookSubscriptionSet.ToList().OrderBy(s => s.ExpiresAt))
            {
                var status = s.Status?.Code ?? "";
                var row = new SubscriptionRow { Id = s.Id };
                if (status != "ACTIVE") row.Warning = App.Translations.EnginePage.SubNotActive;
                else if (s.ExpiresAt.ToLocalTime() <= now) row.Warning = App.Translations.EnginePage.SubExpired;
                else if (s.ExpiresAt.ToLocalTime() <= warnBefore) row.Warning = App.Translations.EnginePage.SubExpiresSoon;
                else if (s.RenewalFailureCount > 0) row.Warning = Texts.Format(App.Translations.EnginePage.FailedRenewals, s.RenewalFailureCount);
                model.Subscriptions.Add(row);
            }
        }
        catch (Exception ex)
        {
            model.CalendarError = Texts.Format(App.Translations.EnginePage.ErrGraph, ex.Message);
            App.Log.Warning($"EngineViewUtils: {model.CalendarError}");
        }
        model.CalendarOpen = model.Running.Concat(model.Queued).Concat(model.Waiting)
            .Where(r => r.Kind == EngineQueue.KindCommand && (r.Name == EngineQueue.CmdCalendarPush || r.Name == EngineQueue.CmdCalendarUnpush))
            .ToList();

        try
        {
            model.Erp = ErpStatus.Compute(db, now);
        }
        catch (Exception ex)
        {
            model.ErpError = Texts.Format(App.Translations.EnginePage.ErrErp, ex.Message);
            App.Log.Warning($"EngineViewUtils: {model.ErpError}");
        }

        try
        {
            model.Integrations = IntegrationStatus.Compute(db);
        }
        catch (Exception ex)
        {
            model.IntegrationsError = Texts.Format(App.Translations.EnginePage.ErrIntegrations, ex.Message);
            App.Log.Warning($"EngineViewUtils: {model.IntegrationsError}");
        }

        return model;
    }

    public sealed class IntegrationRow
    {
        public string Name = "";
        public string State = "";
        public string Detail = "";

        public string Level = "ok";
    }

    private static RunRow ToRow(EngineRun r, DateTime now, bool withLink)
    {
        var row = new RunRow
        {
            Id = r.Id,
            Kind = r.Kind ?? "",
            Name = r.Name ?? "",
            Detail = r.Detail ?? "",
            State = r.State ?? "",
            Reason = r.Reason ?? "",
            Error = r.Error ?? "",
            Model = r.Model ?? "",
            RunAt = r.RunAt,
            StartedAt = r.StartedAt,
            FinishedAt = r.FinishedAt,
            Attempts = r.Attempts,
            DurationMs = r.DurationMs,
            InputTokens = r.InputTokens,
            OutputTokens = r.OutputTokens,
        };

        if (r.State == EngineQueue.Running)
        {
            var since = r.StartedAt ?? r.DateCreated;
            row.Stale = (now - since).TotalMinutes >= EngineQueue.StaleAfterMinutes(r.Kind);
        }
        if (r.State == EngineQueue.Queued)
            row.Deferred = r.RunAt > now;

        if (withLink)
        {
            try
            {
                var activity = r.Activity;
                if (activity != null)
                {
                    row.ActivityUrl = App.Urls.Pages.Activity_detail.Generate(activity);
                    if (r.State == EngineQueue.Waiting)
                        FillWaitsOn(row, activity);
                }
            }
            catch (Exception ex)
            {
                App.Log.Debug($"EngineViewUtils: no link for run {r.Id}: {ex.Message}");
            }
        }

        return row;
    }

    private static void FillWaitsOn(RunRow row, Activity activity)
    {
        try
        {
            row.ActivityFinished = ActivityStatus.IsFinished(activity.ActivityState);

            if (row.Kind != EngineQueue.KindDescribe)
                return;

            var prev = activity.PreviousActivity;
            if (prev == null)
                return;

            row.WaitsOnName = prev.Name ?? "";
            row.WaitsOnState = prev.ActivityState?.Name ?? "";
            row.WaitsOnPlanned = prev.PlannedTo;

            row.WaitsOnFinished = ActivityStatus.IsCompletedState(prev.ActivityState);
            row.WaitsOnUrl = App.Urls.Pages.Activity_detail.Generate(prev);
        }
        catch (Exception ex)
        {

            App.Log.Debug($"EngineViewUtils: could not name what '{activity.Name}' waits for: {ex.Message}");
        }
    }

    private static Guid? SafeActivityId(EngineRun r) => SafeActivity(r)?.Id;

    private static Activity SafeActivity(EngineRun r)
    {
        try { return r.Activity; }
        catch (Exception) { return null; }
    }

    private static bool IsInFlight(string state) => string.Equals(state, WebhookLog.StateReceived, StringComparison.Ordinal);
    private static bool IsError(string state) => (state ?? "").StartsWith("Error", StringComparison.OrdinalIgnoreCase);

    private static DateTime? NextAgentJobRun(HourlyAgentJobs.Job job, RunRow last, DateTime now)
    {
        var period = job.PeriodAt(now);
        if (period <= TimeSpan.Zero || last == null || !last.FinishedAt.HasValue)
            return null;
        if (job.DailyAt.HasValue)
            return HourlyAgentJobs.IsDailyDue(job.DailyAt.Value, last.FinishedAt, now) ? now
                : now.Date + job.DailyAt.Value + TimeSpan.FromDays(now.TimeOfDay < job.DailyAt.Value ? 0 : 1);
        var next = last.FinishedAt.Value + period - HourlyAgentJobs.DueTolerance;
        return next < now ? now : next;
    }

    private static string CadenceLabel(EngineSchedule.Spec spec)
        => spec.Job != null ? Texts.Format(App.Translations.EnginePage.CadAgentJob, spec.Job.Priority, CadenceText(spec.Job.Cadence)) : CadenceText(spec.Cadence);

    private static string CadenceText(string english) => english switch
    {
        "every 5 min (:00 :05 ... :55) and at startup" => App.Translations.EnginePage.CadAgent,
        "daily at 00:00 and at startup" => App.Translations.EnginePage.CadDailyMidnight,
        "daily at 03:00" => App.Translations.EnginePage.CadDaily3,
        "daily at 05:00" => App.Translations.EnginePage.CadDaily5,
        "every 5 min" => App.Translations.EnginePage.Cad5Min,
        "every 15 min" => App.Translations.EnginePage.Cad15Min,
        "every 30 min 7:00-19:30, hourly otherwise" => App.Translations.EnginePage.Cad30MinDay,
        "hourly 7:00-19:30" => App.Translations.EnginePage.CadHourlyDay,
        "every 5 min 7:00-19:30, hourly otherwise - fallback, idle unless a target has SyncFromErp" => App.Translations.EnginePage.CadErpPull,
        "daily, in business hours" => App.Translations.EnginePage.CadDailyBusiness,
        "hourly" => App.Translations.EnginePage.CadHourly,
        "daily, outside business hours" => App.Translations.EnginePage.CadDailyOff,
        _ => english ?? "",
    };

    private static string ScheduleWarning(EngineSchedule.Spec spec, RunRow last, DateTime now)
    {
        if (!spec.Scheduled)
            return App.Translations.EnginePage.WarnNotScheduled;
        if (last == null)
            return App.Translations.EnginePage.WarnNoRun;
        if (last.State == EngineQueue.Failed)
            return App.Translations.EnginePage.WarnLastFailed;
        if (last.StartedAt.HasValue && spec.MaxSilence.HasValue && now - last.StartedAt.Value > spec.MaxSilence.Value)
            return Texts.Format(App.Translations.EnginePage.WarnSilent, Describe(now - last.StartedAt.Value), Describe(spec.MaxSilence.Value));
        return "";
    }

    public static string Describe(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = -span;
        if (span.TotalSeconds < 90) return $"{(int)span.TotalSeconds} s";
        if (span.TotalMinutes < 90) return $"{(int)Math.Round(span.TotalMinutes)} min";
        if (span.TotalHours < 36) return $"{span.TotalHours:0.#} h";
        return Texts.Format(App.Translations.EnginePage.DaysShort, span.TotalDays.ToString("0.#", System.Globalization.CultureInfo.CurrentCulture));
    }

    public static class EngineSchedule
    {
        public sealed class Spec
        {
            public string Name = "";
            public string Cadence = "";
            public bool Scheduled = true;

            public TimeSpan? MaxSilence;

            public HourlyAgentJobs.Job Job;
            public Func<DateTime, DateTime?> NextRun = _ => null;
        }

        public static readonly Spec[] All = Build();

        private static Spec[] Build()
        {
            var specs = new List<Spec>
            {
                Hourly(HourlyAgentJobs.AgentName, "every 5 min (:00 :05 ... :55) and at startup", TimeSpan.FromMinutes(20),
                    0, 5, 10, 15, 20, 25, 30, 35, 40, 45, 50, 55),
            };

            foreach (var job in HourlyAgentJobs.All.OrderBy(j => j.Priority))
            {
                specs.Add(new Spec
                {
                    Name = job.Name,
                    Cadence = $"agent job {job.Priority}: {job.Cadence}",
                    MaxSilence = job.MaxSilence,
                    Job = job,
                });
            }

            specs.Add(Daily("GetAppUsers", "daily at 00:00 and at startup", TimeSpan.FromHours(26), T(0, 0)));
            specs.Add(Daily("RenewOutlookSubscription", "daily at 03:00", TimeSpan.FromHours(26), T(3, 0)));
            return specs.ToArray();
        }

        private static (int Hour, int Minute) T(int hour, int minute) => (hour, minute);

        private static Spec Hourly(string name, string cadence, TimeSpan maxSilence, params int[] minutes)
        {
            var sorted = minutes.OrderBy(m => m).ToArray();
            return new Spec
            {
                Name = name,
                Cadence = cadence,
                MaxSilence = maxSilence,
                NextRun = now =>
                {
                    var hour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0);
                    foreach (var m in sorted)
                    {
                        var candidate = hour.AddMinutes(m);
                        if (candidate > now) return candidate;
                    }
                    return hour.AddHours(1).AddMinutes(sorted[0]);
                },
            };
        }

        private static Spec Daily(string name, string cadence, TimeSpan maxSilence, params (int Hour, int Minute)[] times)
        {
            var sorted = times.OrderBy(t => t.Hour * 60 + t.Minute).ToArray();
            return new Spec
            {
                Name = name,
                Cadence = cadence,
                MaxSilence = maxSilence,
                NextRun = now =>
                {
                    foreach (var t in sorted)
                    {
                        var candidate = now.Date.AddHours(t.Hour).AddMinutes(t.Minute);
                        if (candidate > now) return candidate;
                    }
                    return now.Date.AddDays(1).AddHours(sorted[0].Hour).AddMinutes(sorted[0].Minute);
                },
            };
        }
    }
}
