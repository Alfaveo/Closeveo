namespace Closeveo;

public static class HourlyAgentJobs
{
    public const string AgentName = "HourlyAgent";

    public static readonly TimeSpan Budget = TimeSpan.FromMinutes(4);

    public static readonly TimeSpan DueTolerance = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan BusinessStart = new TimeSpan(7, 0, 0);
    public static readonly TimeSpan BusinessEnd = new TimeSpan(19, 30, 0);

    public sealed class Job
    {
        public string Name = "";
        public int Priority;

        public TimeSpan Every;

        public TimeSpan? OffHoursEvery;

        public TimeSpan? DailyAt;

        public string Cadence = "";
        public Action<AppDatabase> Run = _ => { };

        public TimeSpan PeriodAt(DateTime now)
        {
            if (OffHoursEvery == null || IsBusinessHours(now))
                return Every;
            return OffHoursEvery.Value;
        }

        public TimeSpan MaxSilence
        {
            get
            {
                var longest = OffHoursEvery.HasValue && OffHoursEvery.Value > Every ? OffHoursEvery.Value : Every;
                return longest + longest;
            }
        }
    }

    public static readonly Job[] All =
    {
        new Job
        {
            Priority = 1, Name = "FlushMailQueue", Every = TimeSpan.FromMinutes(5),
            Cadence = "every 5 min", Run = db => MailQueueUtils.Flush(db),
        },
        new Job
        {
            Priority = 2, Name = "PullImapEmails", Every = TimeSpan.FromMinutes(5),
            Cadence = "every 5 min", Run = db => ImapSync.Run(db),
        },
        new Job
        {
            Priority = 3, Name = "EngineTick", Every = TimeSpan.FromMinutes(15),
            Cadence = "every 15 min", Run = db => EngineQueue.Tick(db),
        },
        new Job
        {

            Priority = 3, Name = "InquiryImportJobs", Every = TimeSpan.FromMinutes(5),
            Cadence = "every 5 min", Run = db => EngineQueue.Note(InquiryImportJobRunner.DrainPending(db)),
        },
        new Job
        {

            Priority = 4, Name = "SyncAppUsers", Every = TimeSpan.FromMinutes(5), OffHoursEvery = TimeSpan.FromMinutes(30),
            Cadence = "every 5 min 7:00-19:30, every 30 min otherwise", Run = db =>
            {
                var n = UserUtils.GenerateAppUsers(db);
                if (n > 0) EngineQueue.Note($"added {n} AppUser row(s)");
            },
        },
        new Job
        {

            Priority = 7, Name = "DaySummaries", Every = TimeSpan.FromHours(24), DailyAt = DaySummary.MorningAt,
            Cadence = "daily at 05:00", Run = db => EngineQueue.Note(DaySummary.RunMorning(db)),
        },
        new Job
        {
            Priority = 4, Name = "PullCalendars", Every = TimeSpan.FromMinutes(30), OffHoursEvery = TimeSpan.FromMinutes(60),
            Cadence = "every 30 min 7:00-19:30, hourly otherwise", Run = db => CalendarSync.PullAll(db),
        },
        new Job
        {
            Priority = 5, Name = "SyncOdorikCalls", Every = TimeSpan.FromMinutes(60), OffHoursEvery = TimeSpan.Zero,

            Cadence = "hourly 7:00-19:30", Run = db => TenantRun.Each(db, "SyncOdorikCalls", t => OdorikCalls.Sync(db), TimeSpan.FromMinutes(2)),
        },
        new Job
        {

            Priority = 6, Name = "SyncFromFlowErp", Every = TimeSpan.FromMinutes(5), OffHoursEvery = TimeSpan.FromMinutes(60),
            Cadence = "every 5 min 7:00-19:30, hourly otherwise - fallback, idle unless a target has SyncFromErp", Run = db => FlowErpExporter.PullChanges(db),
        },
        new Job
        {

            Priority = 7, Name = "ErpInvoicing", Every = TimeSpan.FromHours(24), OffHoursEvery = TimeSpan.Zero,
            Cadence = "daily, in business hours", Run = db => EngineQueue.Note(ErpInvoicing.RunDue(db, DateTime.Today)),
        },
        new Job
        {

            Priority = 7, Name = "TagRules", Every = TimeSpan.FromHours(24), OffHoursEvery = TimeSpan.Zero,
            Cadence = "daily, in business hours", Run = db => EngineQueue.Note(TagRules.RunDue(db)),
        },
        new Job
        {

            Priority = 7, Name = "CustomerRetention", Every = TimeSpan.FromHours(24), OffHoursEvery = TimeSpan.Zero,
            Cadence = "daily, in business hours", Run = db => EngineQueue.Note(Retention.RunDue(db)),
        },
        new Job
        {

            Priority = 7, Name = "AssessmentMetrics", Every = TimeSpan.FromMinutes(60), OffHoursEvery = TimeSpan.FromMinutes(60),
            Cadence = "hourly", Run = db => AssessmentMetrics.Backfill(db, 60),
        },
        new Job
        {

            Priority = 8, Name = "ConfigurationVersions", Every = TimeSpan.FromMinutes(60), OffHoursEvery = TimeSpan.FromMinutes(60),
            Cadence = "hourly", Run = db => EngineQueue.Note(ConfigurationVersions.CaptureAllChanged(db)),
        },
        new Job
        {

            Priority = 6, Name = "BookingReminders24h", Every = TimeSpan.FromMinutes(60), OffHoursEvery = TimeSpan.FromMinutes(60),
            Cadence = "hourly", Run = db => EngineQueue.Note(BookingReminders.SendDue24h(db)),
        },
        new Job
        {

            Priority = 8, Name = "DailyQueueHygiene", Every = TimeSpan.FromHours(24), OffHoursEvery = TimeSpan.Zero,
            Cadence = "daily, in business hours", Run = db => EngineQueue.Note(ActivityProposals.ExpireStaleCommitments(db)),
        },
        new Job
        {

            Priority = 9, Name = "AiLogRetention", Every = TimeSpan.Zero, OffHoursEvery = TimeSpan.FromHours(24),
            Cadence = "daily, outside business hours", Run = db => EngineQueue.Note(AiLogRetention.Run(db)),
        },
    };

    public static bool IsBusinessHours(DateTime now)
    {
        var t = now.TimeOfDay;
        return t >= BusinessStart && t <= BusinessEnd;
    }

    public static void Run(AppDatabase db, IBusinessContext ctx)
    {
        if (db == null)
            return;

        var initialized = TenantAdmin.InitializeOperator(db, ctx);

        EngineQueue.RecoverAfterRestart(db);
        DocumentConfig.ConvertAfterStart(db);

        if (Operator.TenantOf(db) == null)
        {
            if (!TenantContext.NoTenantYet(db))
                App.Log.Error("HourlyAgent: no job runs - set the feature Tenancy, Operator tenant, to the code of an active tenant.");
            return;
        }

        var now = DateTime.Now;
        if (AnotherRunInProgress(db, now))
        {
            App.Log.Info("HourlyAgent: a previous run is still in progress - this tick is skipped.");
            return;
        }

        EngineQueue.Track(db, EngineQueue.KindScheduled, AgentName, () => RunDueJobs(db, now));
        if (initialized && db.EngineRunSet.Any(r => r.Kind == EngineQueue.KindScheduled && r.Name == AgentName
            && r.Tenant.Code == "OPERATOR" && r.State == EngineQueue.Done && r.FinishedAt != null))
            App.Log.Info("HourlyAgent: first scheduled run recorded under OPERATOR.");
    }

    private static void RunDueJobs(AppDatabase db, DateTime startedAt)
    {
        var ran = new List<string>();
        var failed = new List<string>();
        var deferred = new List<string>();

        foreach (var job in All.OrderBy(j => j.Priority))
        {
            var now = DateTime.Now;
            if (!IsDue(db, job, now))
                continue;

            if (now - startedAt > Budget)
            {
                deferred.Add(job.Name);
                continue;
            }

            try
            {
                EngineQueue.Track(db, EngineQueue.KindScheduled, job.Name, () => job.Run(db));
                ran.Add(job.Name);
            }
            catch (Exception ex)
            {

                failed.Add(job.Name);
                App.Log.Error($"HourlyAgent: job {job.Name} failed - the remaining jobs continue.", ex);
            }
        }

        var parts = new List<string>();
        parts.Add(ran.Count == 0 ? "nothing was due" : "ran " + string.Join(", ", ran));
        if (failed.Count > 0) parts.Add("failed " + string.Join(", ", failed));
        if (deferred.Count > 0) parts.Add("deferred to the next tick (budget) " + string.Join(", ", deferred));
        EngineQueue.Note(string.Join("; ", parts));
    }

    public static bool IsDue(AppDatabase db, Job job, DateTime now)
    {
        var period = job.PeriodAt(now);
        if (period <= TimeSpan.Zero)
            return false;
        if (job.DailyAt.HasValue)
            return IsDailyDue(job.DailyAt.Value, now.TimeOfDay < job.DailyAt.Value ? null : LastFinished(db, job.Name), now);

        var last = LastFinished(db, job.Name);
        return last == null || now - last.Value >= period - DueTolerance;
    }

    public static bool IsDailyDue(TimeSpan at, DateTime? last, DateTime now)
        => now >= now.Date + at && (last == null || last.Value < now.Date + at);

    public static DateTime? LastFinished(AppDatabase db, string name)
    {
        var row = db.EngineRunSet
            .Where(r => r.Kind == EngineQueue.KindScheduled && r.Name == name && r.FinishedAt != null
                        && (r.State == EngineQueue.Done || r.State == EngineQueue.Failed))
            .OrderByDescending(r => r.FinishedAt)
            .FirstOrDefault();
        return row?.FinishedAt;
    }

    internal static bool AnotherRunInProgress(AppDatabase db, DateTime now)
    {
        var staleBefore = now.AddMinutes(-EngineQueue.StaleAfterMinutesLong);
        return db.EngineRunSet.Any(r => r.Kind == EngineQueue.KindScheduled && r.Name == AgentName
                                        && r.State == EngineQueue.Running
                                        && r.StartedAt != null && r.StartedAt > staleBefore);
    }
}
