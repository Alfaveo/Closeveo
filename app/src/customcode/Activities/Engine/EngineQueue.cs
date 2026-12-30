namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;

public static class EngineQueue
{

    public const string KindStep = "STEP";
    public const string KindDescribe = "DESCRIBE";
    public const string KindCommand = "COMMAND";
    public const string KindAi = "AI";
    public const string KindSync = "SYNC";
    public const string KindScheduled = "SCHEDULED";
    public const string KindEvidence = "EVIDENCE";

    public const string KindAudio = "AUDIO";

    public const string KindDocument = "DOCUMENT";
    public const string OpFillDocument = "FillDocument";

    public const string KindResearch = "RESEARCH";

    public const string KindGenerate = "GENERATE";

    public static bool IsSecondLane(string kind) => kind == KindResearch || kind == KindGenerate;

    public const string Queued = "QUEUED";
    public const string Running = "RUNNING";
    public const string Waiting = "WAITING";
    public const string Done = "DONE";
    public const string Failed = "FAILED";
    public const string Cancelled = "CANCELLED";

    public const string CmdGetAudioFromFireflies = "GetAudioFromFireflies";
    public const string CmdGetSummaryFromFireflies = "GetSummaryFromFireflies";
    public const string CmdCalendarPush = "CalendarPush";
    public const string CmdCalendarUnpush = "CalendarUnpush";
    public const string CmdTwilioRecording = "TwilioRecording";

    public const string CmdBookingFallback = "BookingFallback";

    public const string CmdErpExport = "ErpExport";

    public const string CmdProjectAfterBrief = "ProjectAfterBrief";

    public static readonly int[] ErpRetrySeconds = { 10, 30, 120, 600, 3600 };

    public const string OpEvidenceReaders = "EvidenceReaders";

    public const string OpTranscribe = "AUDIO_TRANSCRIPT";
    public const string OpCallSummary = "AI_CALL_SUMMARY";
    public const string OpCallCommitments = "AI_CALL_COMMITMENTS";

    public const string OpCallCriteria = "AI_CALL_CRITERIA";

    public const string OpAiEnrichActivityDescription = "AiEnrichActivityDescription";
    public const string OpGenerateLossWinReason = "GenerateLossWinReason";

    public const int MaxDispatchers = 1;

    public const int DrainBudgetMinutes = 10;

    public const int WaitForDueSeconds = 180;

    public const int StaleAfterMinutesLong = 60;

    public const int AudioStaleAfterMinutes = 60;

    public const string ParkedPrefix = "parked - ";

    private static readonly DateTime ProcessStartedAt = DateTime.Now;
    private static int restartRecovered;

    public const int RetentionDays = 30;

    public const int RecheckBatchSize = 25;

    public const string ProcessStoppedError = "The process stopped while this run was in progress.";

    public static readonly int[] FirefliesAudioRetrySeconds = { 20, 60, 120 };

    public const int FirefliesSummaryAttempts = 2;
    public const int FirefliesSummaryRetryMinutes = 5;

    public static readonly int[] TwilioRecordingRetrySeconds = { 5, 15, 60 };

    internal static readonly AsyncLocal<EngineRun> Current = new AsyncLocal<EngineRun>();

    private static int activeDispatchers;

    public sealed class CommandPayload
    {
        public string FirefliesId { get; set; }
        public Guid? ActivityId { get; set; }
        public Guid? UserId { get; set; }
        public bool AllowCreate { get; set; } = true;
        public string CallSid { get; set; }
        public bool Force { get; set; }

        public bool UseBackup { get; set; }

        public bool AsEvidence { get; set; }
    }

    public static string FirefliesPayload(string firefliesId, Activity activity, AppUser user, bool asEvidence = false)
        => JsonSerializer.Serialize(new CommandPayload { FirefliesId = firefliesId ?? "", ActivityId = activity?.Id, UserId = user?.Id, AsEvidence = asEvidence });

    public static string TwilioPayload(string callSid, Activity call)
        => JsonSerializer.Serialize(new CommandPayload { CallSid = callSid ?? "", ActivityId = call?.Id });

    public static string CalendarPayload(bool allowCreate)
        => JsonSerializer.Serialize(new CommandPayload { AllowCreate = allowCreate });

    public static string StepPayload(bool force, bool useBackup = false)
        => JsonSerializer.Serialize(new CommandPayload { Force = force, UseBackup = useBackup });

    public static CommandPayload ParsePayload(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new CommandPayload();
        try
        {
            return JsonSerializer.Deserialize<CommandPayload>(json) ?? new CommandPayload();
        }
        catch (Exception ex)
        {
            App.Log.Warning($"EngineQueue: payload is not readable ({ex.Message}): {Shorten(json, 200)}");
            return new CommandPayload();
        }
    }

    public static EngineRun Enqueue(AppDatabase db, string kind, string name, Activity activity = null,
        string payload = null, DateTime? runAt = null, string detail = null, long attempts = 0, GeneratedDocument document = null)
    {
        if (db == null)
            return null;

        try
        {
            var now = DateTime.Now;
            var due = runAt ?? now;

            if (activity != null || document != null)
            {
                var open = document != null
                    ? db.EngineRunSet.FirstOrDefault(r => r.Document == document && r.Kind == kind && r.Name == name
                                                          && (r.State == Queued || r.State == Waiting))
                    : db.EngineRunSet.FirstOrDefault(r => r.Activity == activity && r.Kind == kind && r.Name == name
                                                          && (r.State == Queued || r.State == Waiting));
                if (open != null)
                {
                    if (open.State == Waiting || open.RunAt > due)
                    {
                        open.State = Queued;
                        open.RunAt = due;
                        open.Reason = "";
                        Save(db, $"requeue of a waiting {kind}/{name}");
                    }
                    WakeIfDue(open.RunAt, kind);
                    return open;
                }
            }

            var row = db.EngineRunSet.Add(new EngineRun
            {
                Kind = kind ?? "",
                Name = name ?? "",
                Detail = detail ?? activity?.Name ?? document?.Name ?? "",
                State = Queued,
                RunAt = due,
                Payload = payload ?? "",
                Attempts = attempts,
                Activity = activity,
                Document = document,
                Tenant = RunTenant(db, activity, document),
            });
            Save(db, $"enqueue {kind}/{name}");
            WakeIfDue(due, kind);
            return row;
        }
        catch (Exception ex)
        {
            App.Log.Error($"EngineQueue: could not enqueue {kind}/{name}", ex);
            return null;
        }
    }

    public static EngineRun EnqueueDocument(AppDatabase db, GeneratedDocument document, long attempts = 0)
        => document == null ? null : Enqueue(db, KindDocument, OpFillDocument, attempts: attempts, document: document);

    public static bool HasActiveDocumentRun(AppDatabase db, GeneratedDocument document)
        => db != null && document != null && db.EngineRunSet.Any(r => r.Document == document && (r.State == Queued || r.State == Running));

    internal static void CancelDocumentRuns(AppDatabase db, GeneratedDocument document, string why)
    {
        foreach (var row in db.EngineRunSet.Where(r => r.Document == document && (r.State == Queued || r.State == Waiting)).ToList())
            Cancel(db, row, why);
    }

    private static EngineRun NewestDocumentRun(AppDatabase db, GeneratedDocument document)
        => db.EngineRunSet.Where(r => r.Document == document).ToList()
            .OrderByDescending(r => r.StartedAt ?? r.DateCreated).FirstOrDefault();

    public static string DescribeDocumentRun(AppDatabase db, GeneratedDocument document)
    {
        if (db == null || document == null)
            return null;
        try
        {
            var newest = NewestDocumentRun(db, document);
            if (newest == null || document.FilledAt.HasValue)
                return null;
            switch (newest.State)
            {
                case Running:
                    return Texts.Format(App.Translations.Status.FillingDocument, Hm(newest.StartedAt ?? newest.RunAt));
                case Queued:
                    return Texts.Format(App.Translations.Documents.FillQueued, Hm(newest.RunAt));
                case Waiting:
                    return Texts.Format(App.Translations.Status.WaitingForInput, newest.Reason);
                case Failed when RetryPending(newest, document, DateTime.Now):
                    return Texts.Format(App.Translations.Documents.FillWillRetry, Shorten(newest.Error, 300), Hm(RetryDueAt(newest)));
            }
            return null;
        }
        catch (Exception ex)
        {
            App.Log.Debug($"EngineQueue.DescribeDocumentRun: {ex.Message}");
            return null;
        }
    }

    public static EngineRun EnqueueStep(AppDatabase db, Activity activity, bool force = false, long attempts = 0)
    {
        if (db == null || activity == null)
            return null;

        var da = activity?.DefaultActivity;
        var name = da?.StepOperation?.Code;
        if (string.IsNullOrWhiteSpace(name))
            name = KindStep;

        var row = Enqueue(db, KindStep, name, activity, StepPayload(force), attempts: attempts);
        if (force && row != null && !ParsePayload(row.Payload).Force)
        {

            row.Payload = StepPayload(true);
            Save(db, "force flag on a queued step");
        }
        return row;
    }

    public static bool EnqueueStepIfEngine(AppDatabase db, Activity activity)
    {
        if (activity == null)
            return false;

        var da = activity?.DefaultActivity;
        if (StepRunner.IsPlainActivity(da))
            return false;

        if (ActivityUtils.IsCancelled(activity))
            return true;

        return EnqueueStep(db, activity) != null;
    }

    public static EngineRun EnqueueDescribe(AppDatabase db, Activity activity, string operation, long attempts = 0)
        => activity == null ? null : Enqueue(db, KindDescribe, operation ?? OpAiEnrichActivityDescription, activity,
            attempts: attempts);

    public static EngineRun EnqueueAudio(AppDatabase db, Activity call, string operation, bool force = false, long attempts = 0,
        bool useBackup = false)
    {
        if (db == null || call == null)
            return null;

        var payload = StepPayload(force, useBackup);
        var row = Enqueue(db, KindAudio, operation, call, payload, attempts: attempts);
        if (force && row != null && row.Payload != payload)
        {

            row.Payload = payload;
            Save(db, "explicit request on a queued call-evidence run");
        }
        return row;
    }

    public static EngineRun ScheduleCommand(AppDatabase db, string name, string payloadJson, DateTime runAt,
        Activity activity = null, string detail = null)
        => Enqueue(db, KindCommand, name, activity, payloadJson, runAt, detail);

    public static string DescribeOperationFor(Activity child)
    {
        if (child == null)
            return null;

        if (child.Type == ActivityType.PhoneCall || child.Type == ActivityType.Meeting || child.Type == ActivityType.OutgoingEmail)
            return OpAiEnrichActivityDescription;

        if (child.Type == ActivityType.Task && PromptLookup.Live(child?.DefaultActivity?.InputPrompt) != null)
        {

            if (ErpProjects.SendsAfterBrief(child.DefaultActivity))
                return OpAiEnrichActivityDescription;

            Activity prev = null;
            prev = child.PreviousActivity;

            var decided = child.Deal?.DealStage == DealStage._7WON
                       || child.Deal?.DealStage == DealStage._9LOST
                       || prev?.ActivityState == ActivityState.WON
                       || prev?.ActivityState == ActivityState.LOST
                       || LossWinReason.RuleDecision(prev) != null;
            return decided ? OpGenerateLossWinReason : OpAiEnrichActivityDescription;
        }

        return null;
    }

    public static int WakeDependents(AppDatabase db, Activity activity)
    {
        if (db == null || activity == null)
            return 0;

        try
        {

            var evaluated = StepRunner.IsAssessmentStep(activity.DefaultActivity)
                && !string.IsNullOrWhiteSpace(activity.ActivitySummary)
                && activity.PreviousActivity != null
                    ? activity.PreviousActivity
                    : activity;
            if (!ActivityStatus.IsEvaluationComplete(db, evaluated))
                return 0;

            DocumentFill.WakeWaiting(db, evaluated);

            var deal = evaluated.Deal;
            Activity[] waiting = deal != null
                ? db.ActivitySet.Where(a => a != evaluated && a.WaitingForPreviousActivity && a.ActivityState != ActivityState.CANCEL
                      && (a.PreviousActivity == evaluated || a.Deal == deal)).ToArray()
                : db.ActivitySet.Where(a => a != evaluated && a.WaitingForPreviousActivity && a.ActivityState != ActivityState.CANCEL
                      && a.PreviousActivity == evaluated).ToArray();

            var woken = 0;
            foreach (var child in waiting)
            {
                if (!child.WaitingForPreviousActivity)
                    continue;

                if (!StepRunner.IsPlainActivity(child?.DefaultActivity))
                {
                    if (EnqueueStep(db, child) != null) woken++;
                    continue;
                }

                if (ActivityStatus.IsFinished(child.ActivityState))
                {
                    child.WaitingForPreviousActivity = false;
                    db.SaveChanges();
                    continue;
                }

                var op = DescribeOperationFor(child);
                if (op != null)
                {
                    if (EnqueueDescribe(db, child, op) != null) woken++;
                    continue;
                }

                child.WaitingForPreviousActivity = false;
                db.SaveChanges();
            }

            if (woken > 0)
                App.Log.Info($"EngineQueue: '{evaluated.Name}' is evaluated - {woken} dependent activit{(woken == 1 ? "y" : "ies")} queued.");
            return woken;
        }
        catch (Exception ex)
        {
            App.Log.Error($"EngineQueue.WakeDependents: '{activity.Name}' failed", ex);
            return 0;
        }
    }

    public static int RequeueParkedDependents(AppDatabase db, Activity source, string why)
    {
        if (db == null || source == null)
            return 0;

        try
        {
            var parked = db.ActivitySet.Where(a => a.PreviousActivity == source && a.WaitingForPreviousActivity
                    && a.ActivityState != ActivityState.CANCEL)
                .ToArray()
                .Where(a => StepRunner.IsPlainActivity(a?.DefaultActivity) && !ActivityStatus.IsFinished(a.ActivityState))
                .ToArray();

            var queued = 0;
            foreach (var child in parked)
            {
                var op = DescribeOperationFor(child);
                if (op == null)
                {
                    child.WaitingForPreviousActivity = false;
                    db.SaveChanges();
                    continue;
                }
                if (EnqueueDescribe(db, child, op) != null)
                    queued++;
            }

            if (queued > 0)
                App.Log.Info($"EngineQueue: {why} - {queued} parked follow-up(s) queued to decide again.");
            return queued;
        }
        catch (Exception ex)
        {
            App.Log.Error($"EngineQueue.RequeueParkedDependents: '{source.Name}' failed", ex);
            return 0;
        }
    }

    public static bool Cancel(AppDatabase db, EngineRun row, string why)
    {
        if (db == null || row == null || (row.State != Queued && row.State != Waiting))
            return false;

        row.State = Cancelled;
        row.FinishedAt = DateTime.Now;
        row.Reason = why ?? "";
        return Save(db, $"cancel {row.Kind}/{row.Name}");
    }

    public static int CancelOpenDescribes(AppDatabase db, Activity activity, string why)
    {
        if (db == null || activity == null)
            return 0;

        try
        {
            var open = db.EngineRunSet
                .Where(r => r.Activity == activity && r.Kind == KindDescribe
                            && (r.State == Queued || r.State == Waiting))
                .ToList();

            var cancelled = 0;
            foreach (var row in open)
                if (Cancel(db, row, why)) cancelled++;

            if (cancelled > 0)
                App.Log.Info($"EngineQueue: '{activity.Name}' was finished - {cancelled} open description row(s) cancelled.");
            return cancelled;
        }
        catch (Exception ex)
        {
            App.Log.Warning($"EngineQueue.CancelOpenDescribes: '{activity.Name}' failed: {ex.Message}");
            return 0;
        }
    }

    public static void Note(string text)
    {
        var row = Current.Value;
        if (row == null || string.IsNullOrWhiteSpace(text))
            return;
        row.Reason = Shorten(text, 1000);
    }

    public static string DescribeOpenRun(AppDatabase db, Activity activity)
    {
        if (db == null || activity == null)
            return null;

        try
        {
            var open = db.EngineRunSet
                .Where(r => r.Activity == activity && (r.State == Queued || r.State == Running || r.State == Waiting))
                .ToList()
                .OrderByDescending(r => r.DateCreated)
                .FirstOrDefault();
            if (open == null)
                return null;

            var what = WorkLabel(open);

            var why = open.State == Queued && !string.IsNullOrWhiteSpace(open.Reason) ? $" ({Shorten(open.Reason, 200)})" : "";
            switch (open.State)
            {

                case Running when open.Kind == KindStep && open.Name == StepOperation.DOCUMENT_FILL.Code:
                    return Texts.Format(App.Translations.Status.FillingDocument, Hm(open.StartedAt ?? open.RunAt));
                case Running:
                    return Texts.Format(App.Translations.Status.EngineWorking, what, Hm(open.StartedAt ?? open.RunAt));
                case Queued:
                    return open.RunAt > DateTime.Now
                        ? Texts.Format(App.Translations.Status.QueuedLater, what, Hm(open.RunAt), why)
                        : Texts.Format(App.Translations.Status.QueuedNow, what, Hm(open.RunAt), why);
                default:
                    return string.IsNullOrWhiteSpace(open.Reason)
                        ? Texts.Format(App.Translations.Status.WaitingInEngine, what)
                        : Texts.Format(App.Translations.Status.WaitingForInput, open.Reason);
            }
        }
        catch (Exception ex)
        {
            App.Log.Debug($"EngineQueue.DescribeOpenRun: {ex.Message}");
            return null;
        }
    }

    internal static Action WakeOverride = null;

    public static void Wake()
    {
        try
        {
            if (WakeOverride != null)
            {
                WakeOverride();
                return;
            }
            App.Commands.RunEngineQueue.InvokeAsync(App.Security.TechnicalUsers.System);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"EngineQueue: could not wake the dispatcher: {ex.Message}");
        }
    }

    internal static Action WakeResearchOverride = null;

    public static void WakeResearch()
    {
        try
        {
            if (WakeResearchOverride != null)
            {
                WakeResearchOverride();
                return;
            }
            App.Commands.RunResearchQueue.InvokeAsync(App.Security.TechnicalUsers.System);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"EngineQueue: could not wake the research dispatcher: {ex.Message}");
        }
    }

    private static void WakeIfDue(DateTime runAt, string kind = null)
    {
        if (runAt > DateTime.Now.AddSeconds(WaitForDueSeconds))
            return;
        if (IsSecondLane(kind))
            WakeResearch();
        else
            Wake();
    }

    public static void Track(AppDatabase db, string kind, string name, Action work, Activity activity = null,
        string detail = null, string payload = null)
        => Track<object>(db, kind, name, () => { work(); return null; }, activity, detail, payload: payload);

    public static T Track<T>(AppDatabase db, string kind, string name, Func<T> work, Activity activity = null,
        string detail = null, Func<T, bool> succeeded = null, Func<T, string> describe = null, string payload = null)
    {
        using var perf = PerfMonitor.Op($"{kind}/{name}", detail);
        var row = Start(db, kind, name, activity, detail, payload);
        var previous = Current.Value;
        Current.Value = row;
        AiService.LastCallStats = null;
        var watch = Stopwatch.StartNew();
        try
        {
            var result = work();
            var ok = succeeded == null || succeeded(result);
            var text = describe?.Invoke(result);
            Close(db, row, watch, ok ? Done : Failed, ok ? text : null, ok ? null : (text ?? "The operation reported a failure."));
            return result;
        }
        catch (Exception ex)
        {
            Close(db, row, watch, Failed, null, ex.Message);
            throw;
        }
        finally
        {
            Current.Value = previous;
        }
    }

    public static bool FinishedRunSince(AppDatabase db, Activity activity, DateTime since)
    {
        if (db == null || activity == null)
            return false;
        try
        {
            return db.EngineRunSet.Any(r => r.Activity == activity && r.FinishedAt != null && r.FinishedAt >= since);
        }
        catch (Exception ex)
        {

            App.Log.Warning($"EngineQueue: could not read the runs of '{activity.Name}' ({ex.Message}).");
            return false;
        }
    }

    internal static EngineRun NewestRunOf(AppDatabase db, Activity activity)
    {
        if (db == null || activity == null)
            return null;
        return db.EngineRunSet
            .Where(r => r.Activity == activity && (r.Kind == KindStep || r.Kind == KindDescribe || r.Kind == KindAudio))
            .AsEnumerable()
            .OrderByDescending(r => r.StartedAt ?? r.DateCreated)
            .FirstOrDefault();
    }

    internal static string WorkLabel(EngineRun row)
    {
        if (row == null)
            return App.Translations.Status.WorkProcessing;
        switch (row.Name)
        {
            case OpFillDocument: return App.Translations.Documents.WorkDocument;
            case OpTranscribe: return App.Translations.Status.WorkTranscript;
            case OpCallSummary: return App.Translations.Status.WorkCallSummary;
            case OpCallCommitments: return App.Translations.Status.WorkEvidence;
            case OpCallCriteria: return App.Translations.Status.WorkEvidence;
            case OpEvidenceReaders: return App.Translations.Status.WorkEvidence;
            case OpAiEnrichActivityDescription: return App.Translations.Status.WorkActivityText;
            case OpGenerateLossWinReason: return App.Translations.Status.WorkLossWinReason;
        }
        return row.Kind == KindStep && !string.IsNullOrWhiteSpace(row.Name)
            ? Texts.Format(App.Translations.Status.WorkStep, row.Name)
            : App.Translations.Status.WorkProcessing;
    }

    internal static string DescribePendingRetry(AppDatabase db, Activity activity)
    {
        try
        {
            var newest = NewestRunOf(db, activity);
            if (newest == null || !RetryPending(newest, activity, DateTime.Now))
                return null;

            var cap = ActivityRecovery.MaxRecoveryAttemptsFor(activity);
            var error = Shorten(string.IsNullOrWhiteSpace(newest.Error) ? App.Translations.Status.NoErrorText : newest.Error.Trim(), 200);
            return Texts.Format(App.Translations.Status.PendingRetry, Capitalize(WorkLabel(newest)),
                Hm(newest.FinishedAt), error,
                Hm(RetryDueAt(newest)), newest.Attempts + 1, cap);
        }
        catch (Exception ex)
        {
            App.Log.Debug($"EngineQueue.DescribePendingRetry: {ex.Message}");
            return null;
        }
    }

    internal static string Capitalize(string s)
        => string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s.Substring(1);

    private static string Hm(DateTime? t) => t.HasValue ? t.Value.ToString("HH:mm") : "";

    public static (long Attempts, DateTime? LastAt) AttemptsOf(AppDatabase db, Activity activity)
    {
        if (db == null || activity == null)
            return (0, null);
        try
        {
            var newest = NewestRunOf(db, activity);

            if (newest == null)
                return (0, null);

            var at = newest.StartedAt ?? newest.DateCreated;
            return newest.State == Done ? (0, at) : (newest.Attempts, at);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"EngineQueue: could not read the attempts of '{activity.Name}' ({ex.Message}).");
            return (0, null);
        }
    }

    public static bool EvidenceAlreadyRead(AppDatabase db, Activity call, string fingerprint)
    {
        if (db == null || call == null || string.IsNullOrWhiteSpace(fingerprint))
            return false;

        try
        {
            var inFlightSince = DateTime.Now.AddMinutes(-ActivityStatus.AiStaleAfterMinutes);
            return db.EngineRunSet
                .Where(r => r.Activity == call && r.Kind == KindEvidence && r.Name == OpEvidenceReaders)
                .AsEnumerable()
                .Any(r => r.Payload == fingerprint
                          && (r.State == Done

                              || (r.State == Running && (r.StartedAt ?? r.DateCreated) > inFlightSince)));
        }
        catch (Exception ex)
        {

            App.Log.Warning($"EngineQueue: could not check the evidence claim of '{call.Name}' ({ex.Message}) — running the readers.");
            return false;
        }
    }

    public static void TrackEvidenceReaders(AppDatabase db, Activity call, string fingerprint, Action work)
        => Track(db, KindEvidence, OpEvidenceReaders, work, call, payload: fingerprint);

    internal static EngineRun BeginInlineAi(AppDatabase db, Activity activity, string operation)
    {
        if (db == null || Current.Value != null)
            return null;

        try
        {
            var now = DateTime.Now;
            var row = db.EngineRunSet.Add(new EngineRun
            {
                Kind = KindAi,
                Name = string.IsNullOrWhiteSpace(operation) ? KindAi : operation,
                Detail = activity?.Name ?? "",
                State = Running,
                RunAt = now,
                StartedAt = now,
                Attempts = 1,
                Activity = activity,
                Tenant = RunTenant(db, activity),
            });
            Current.Value = row;
            return row;
        }
        catch (Exception ex)
        {
            App.Log.Debug($"EngineQueue: could not open an AI row for {operation}: {ex.Message}");
            return null;
        }
    }

    internal static void EndInlineAi(EngineRun row, bool failed, string error = null)
    {
        if (row == null)
            return;

        if (Current.Value == row)
            Current.Value = null;

        var now = DateTime.Now;
        row.State = failed ? Failed : Done;
        row.FinishedAt = now;
        row.DurationMs = (long)(now - (row.StartedAt ?? now)).TotalMilliseconds;
        if (failed)
            row.Error = Shorten(error ?? App.Translations.Engine.OperationFailed, 2000);
    }

    internal static void RecordModelCall(AppDatabase db, AiService.CallStats stats, bool failed, string error, string context)
    {
        if (stats == null)
            return;

        var row = Current.Value;

        AiCostLedger.Record(db, stats, failed, context, row);

        if (row != null)
        {

            var input = row.InputTokens + (stats.InputTokens ?? 0);
            var output = row.OutputTokens + (stats.OutputTokens ?? 0);
            CopyStats(row, stats);
            row.InputTokens = input;
            row.OutputTokens = output;
            return;
        }

        if (db == null)
            return;

        try
        {
            var now = DateTime.Now;
            var own = new EngineRun
            {
                Kind = KindAi,
                Name = "AiService",
                Detail = context ?? "",
                State = failed ? Failed : Done,
                RunAt = now,
                StartedAt = now.AddMilliseconds(-stats.ElapsedMs),
                FinishedAt = now,
                DurationMs = stats.ElapsedMs,
                Attempts = stats.Attempts,
                Error = failed ? Shorten(error ?? App.Translations.Engine.ModelCallFailed, 2000) : "",
            };
            CopyStats(own, stats);
            db.EngineRunSet.Add(own);
        }
        catch (Exception ex)
        {
            App.Log.Debug($"EngineQueue: could not record a model call: {ex.Message}");
        }
    }

    private static EngineRun Start(AppDatabase db, string kind, string name, Activity activity, string detail,
        string payload = null)
    {
        if (db == null)
            return null;
        try
        {
            var now = DateTime.Now;
            var row = db.EngineRunSet.Add(new EngineRun
            {
                Kind = kind ?? "",
                Name = name ?? "",
                Detail = detail ?? activity?.Name ?? "",
                State = Running,
                RunAt = now,
                StartedAt = now,
                Attempts = 1,
                Payload = payload ?? "",
                Activity = activity,
                Tenant = RunTenant(db, activity),
            });
            if (Save(db, $"start of {kind}/{name}"))
                return row;

            db.EngineRunSet.Delete(row);
            return null;
        }
        catch (Exception ex)
        {
            App.Log.Warning($"EngineQueue: could not record the start of {kind}/{name}: {ex.Message}");
            return null;
        }
    }

    private static void Close(AppDatabase db, EngineRun row, Stopwatch watch, string state, string reason, string error)
    {
        if (db == null || row == null)
            return;

        var finishedAt = DateTime.Now;
        var duration = watch?.ElapsedMilliseconds ?? 0;
        var stats = AiService.LastCallStats;
        var keptReason = row.Reason;
        var target = row;

        ConcurrentSave.Run(db,
            reload: () => { target = db.EngineRunSet.FirstOrDefault(r => r.Id == row.Id) ?? row; },
            apply: () =>
            {
                target.State = state;
                target.FinishedAt = finishedAt;
                target.DurationMs = duration;
                if (!string.IsNullOrWhiteSpace(reason)) target.Reason = Shorten(reason, 1000);
                else if (!string.IsNullOrWhiteSpace(keptReason)) target.Reason = keptReason;
                if (error != null) target.Error = Shorten(error, 2000);
                if (string.IsNullOrEmpty(target.Model))
                    CopyStats(target, stats);
                return true;
            },
            what: $"close of engine run {row.Kind}/{row.Name}");
    }

    private static void CopyStats(EngineRun row, AiService.CallStats stats)
    {
        if (row == null || stats == null)
            return;
        row.Provider = stats.Provider ?? "";
        row.Model = stats.Model ?? "";
        row.InputTokens = stats.InputTokens ?? 0;
        row.OutputTokens = stats.OutputTokens ?? 0;
    }

    public static void Drain(AppDatabase db) => DrainLane(db, research: false);

    public static void DrainResearch(AppDatabase db) => DrainLane(db, research: true);

    private static int activeResearchDispatchers;

    private static System.Linq.Expressions.Expression<Func<EngineRun, bool>> LaneFilter(bool research)
    {
        if (research)
            return r => r.Kind == KindResearch || r.Kind == KindGenerate;
        return r => r.Kind != KindResearch && r.Kind != KindGenerate;
    }

    private static void DrainLane(AppDatabase db, bool research)
    {
        if (db == null)
            return;

        ref var active = ref (research ? ref activeResearchDispatchers : ref activeDispatchers);
        var lane = LaneFilter(research);
        var laneName = research ? "research dispatcher" : "dispatcher";

        if (Interlocked.Increment(ref active) > MaxDispatchers)
        {
            Interlocked.Decrement(ref active);
            App.Log.Debug($"EngineQueue: a {laneName} is already running, this one leaves.");
            return;
        }

        var processed = 0;
        var handOver = false;
        try
        {
            var deadline = DateTime.Now.AddMinutes(DrainBudgetMinutes);

            while (DateTime.Now < deadline)
            {
                var now = DateTime.Now;
                var next = db.EngineRunSet.Where(lane)
                    .Where(r => r.State == Queued && r.RunAt <= now)
                    .OrderBy(r => r.RunAt)
                    .ThenBy(r => r.DateCreated)
                    .FirstOrDefault();

                if (next == null)
                {

                    var upcoming = db.EngineRunSet.Where(lane)
                        .Where(r => r.State == Queued && r.RunAt > now)
                        .OrderBy(r => r.RunAt)
                        .FirstOrDefault();
                    if (upcoming == null)
                        break;

                    var wait = upcoming.RunAt - DateTime.Now;
                    if (wait > TimeSpan.FromSeconds(WaitForDueSeconds) || DateTime.Now + wait > deadline)
                        break;
                    if (wait > TimeSpan.Zero)
                        Thread.Sleep(wait);
                    continue;
                }

                if (!Claim(db, next))
                {

                    break;
                }

                Execute(db, next);
                processed++;
            }

            if (processed > 0)
                App.Log.Info($"EngineQueue: {laneName} finished after {processed} run(s).");

            var stillDue = DateTime.Now;
            handOver = db.EngineRunSet.Where(lane).Any(r => r.State == Queued && r.RunAt <= stillDue);
        }
        catch (Exception ex)
        {
            App.Log.Error($"EngineQueue: {laneName} failed after {processed} run(s)", ex);
        }
        finally
        {
            Interlocked.Decrement(ref active);
        }

        if (handOver && research)
            WakeResearch();
        else if (handOver)
            Wake();
    }

    private static bool Claim(AppDatabase db, EngineRun row)
    {
        try
        {
            row.State = Running;
            row.StartedAt = DateTime.Now;
            row.Attempts = row.Attempts + 1;
            db.SaveChangesWithoutEventPropagation();
            return true;
        }
        catch (Exception ex)
        {
            if (ConcurrentSave.IsConcurrencyConflict(ex))
                App.Log.Debug($"EngineQueue: run {row.Kind}/{row.Name} was claimed by another dispatcher.");
            else
                App.Log.Warning($"EngineQueue: could not claim run {row.Kind}/{row.Name}: {ex.Message}");
            return false;
        }
    }

    private sealed class Outcome
    {
        public string State;
        public string Reason;
        public string Error;
        public TimeSpan? RetryAfter;

        public static Outcome Ok(string reason) => new Outcome { State = Done, Reason = reason };
        public static Outcome Wait(string reason) => new Outcome { State = Waiting, Reason = reason };
        public static Outcome Fail(string error) => new Outcome { State = Failed, Error = error };
        public static Outcome Retry(string why, TimeSpan after) => new Outcome { State = Failed, Error = why, RetryAfter = after };
    }

    private static Tenant RunTenant(AppDatabase db, Activity activity, GeneratedDocument document = null)
        => document?.Tenant ?? document?.Deal?.Tenant
            ?? activity?.Deal?.Tenant ?? activity?.Tenant ?? TenantRun.Ambient(db);

    private static void Execute(AppDatabase db, EngineRun row)
    {
        using var perf = PerfMonitor.Op($"{row.Kind}/{row.Name}", row.Detail);
        var previous = Current.Value;
        Current.Value = row;

        using var tenantScope = TenantRun.Enter(row.Tenant?.Id ?? (row.Document != null ? RunTenant(db, null, row.Document)?.Id
            : row.Activity != null ? TenantConfig.TenantIdOf(row.Activity) : TenantRun.AmbientId));

        using var languageScope = Texts.For(row.Tenant ?? RunTenant(db, row.Activity, row.Document));
        AiService.LastCallStats = null;
        var watch = Stopwatch.StartNew();
        try
        {
            Outcome outcome;
            switch (row.Kind)
            {
                case KindCommand: outcome = ExecuteCommand(db, row); break;
                case KindStep: outcome = ExecuteStep(db, row); break;
                case KindDescribe: outcome = ExecuteDescribe(db, row); break;
                case KindDocument: outcome = ExecuteDocument(db, row); break;
                case KindAudio: outcome = ExecuteAudio(db, row); break;

                case KindResearch: outcome = Outcome.Ok(CompanyResearch.RunQueued(db, row)); break;

                case KindGenerate:
                    outcome = Outcome.Ok(row.Name == AnalysisAutopilot.QueueName ? AnalysisAutopilot.RunQueued(db, row) : ConfigGenerator.RunQueued(db, row));
                    break;
                default: outcome = Outcome.Fail(Texts.Format(App.Translations.Engine.DispatcherDoesKnowKind, row.Kind)); break;
            }
            Apply(db, row, watch, outcome);
        }
        catch (Exception ex)
        {
            App.Log.Error($"EngineQueue: run {row.Kind}/{row.Name} ('{row.Detail}') failed", ex);
            Apply(db, row, watch, Outcome.Fail($"{ex.GetType().Name}: {ex.Message}"));
        }
        finally
        {
            Current.Value = previous;
        }
    }

    private static void Apply(AppDatabase db, EngineRun row, Stopwatch watch, Outcome outcome)
    {
        var note = row.Reason;
        Close(db, row, watch, outcome.State, outcome.Reason ?? note, outcome.Error ?? (outcome.State == Failed ? "" : null));

        if (outcome.RetryAfter.HasValue)
        {
            var again = Enqueue(db, row.Kind, row.Name, row.Activity, row.Payload, DateTime.Now + outcome.RetryAfter.Value,
                row.Detail, attempts: row.Attempts, document: row.Document);
            if (again != null)
            {
                again.Reason = Shorten(Texts.Format(App.Translations.Engine.RetryAfter, row.Attempts + 1, outcome.Error), 1000);
                Save(db, "reason of a retry row");
            }
        }
        else if (outcome.State == Failed)
        {
            ReleaseAfterFinalFailure(db, row, outcome.Error);
        }
    }

    private static void ReleaseAfterFinalFailure(AppDatabase db, EngineRun row, string error)
    {
        try
        {
            var activity = row.Activity;
            if (activity == null || activity.ActivityState != ActivityState.AI)
                return;

            var retried = (row.Kind == KindStep || row.Kind == KindDescribe || row.Kind == KindAudio)
                          && row.Attempts < ActivityRecovery.MaxRecoveryAttemptsFor(activity)
                          && !ActivityRecovery.IsPermanentFailure(error);
            if (!retried)
                AiOwnership.Release(db, activity, $"the AI failed for good ({Shorten(error, 200)})");
        }
        catch (Exception ex)
        {
            App.Log.Warning($"EngineQueue: the hand-over after a failed {row.Kind}/{row.Name} failed ({ex.Message}); the sweep will hand it over.");
        }
    }

    private static Outcome ExecuteCommand(AppDatabase db, EngineRun row)
    {
        var payload = ParsePayload(row.Payload);

        switch (row.Name)
        {
            case CmdGetAudioFromFireflies:
                {
                    var firefliesId = payload.FirefliesId ?? "";
                    var target = ActivityOf(db, payload) ?? row.Activity;
                    var result = FirefliesImport.ImportAudio(db, firefliesId, target, UserOf(db, payload));
                    if (result.Success)
                        return Outcome.Ok(result.Message);

                    if (result.RetryLater)
                    {

                        var index = (int)row.Attempts;
                        if (index < FirefliesAudioRetrySeconds.Length)
                            return Outcome.Retry(result.Message, TimeSpan.FromSeconds(FirefliesAudioRetrySeconds[index]));

                        FirefliesImport.MarkAudioImportFailed(db, target, firefliesId, result.Message);
                        return Outcome.Fail(Texts.Format(App.Translations.Engine.GaveUpAfterAttempts, row.Attempts + 1, result.Message));
                    }

                    FirefliesImport.MarkAudioImportFailed(db, target, firefliesId, result.Message);
                    return Outcome.Fail(result.Message);
                }

            case CmdGetSummaryFromFireflies:
                {
                    try
                    {
                        var result = FirefliesImport.ImportSummary(db, payload.FirefliesId ?? "",
                            ActivityOf(db, payload) ?? row.Activity, UserOf(db, payload), payload.AsEvidence);
                        return result.Success ? Outcome.Ok(result.Message) : Outcome.Fail(result.Message);
                    }
                    catch (Exception ex) when (row.Attempts < FirefliesSummaryAttempts)
                    {

                        return Outcome.Retry($"{ex.GetType().Name}: {ex.Message}", TimeSpan.FromMinutes(FirefliesSummaryRetryMinutes));
                    }
                }

            case CmdCalendarPush:
                {
                    var activity = row.Activity;
                    if (activity == null)
                        return Outcome.Fail(App.Translations.Engine.ActivityLongerExists);
                    var result = CalendarSync.Push(db, activity, null, allowCreate: payload.AllowCreate);
                    return result.Success ? Outcome.Ok(result.Message) : Outcome.Fail(result.Message);
                }

            case CmdCalendarUnpush:
                {
                    var activity = row.Activity;
                    if (activity == null)
                        return Outcome.Fail(App.Translations.Engine.ActivityLongerExists);
                    var result = CalendarSync.Unpush(db, activity);
                    return result.Success ? Outcome.Ok(result.Message) : Outcome.Fail(result.Message);
                }

            case CmdBookingFallback:
                return Outcome.Ok(MeetingBookingUtils.PromoteUnclaimedBooking(db, row.Activity));

            case CmdErpExport:
                {
                    var result = FlowErpExporter.ExportFromQueue(db, row.Activity);
                    if (result.Success)
                        return Outcome.Ok(result.Message);
                    if (result.RetryLater)
                    {
                        var index = (int)row.Attempts;
                        if (index < ErpRetrySeconds.Length)
                            return Outcome.Retry(result.Message, TimeSpan.FromSeconds(ErpRetrySeconds[index]));
                        return Outcome.Fail(Texts.Format(App.Translations.Engine.GaveUpAfterAttempts, row.Attempts + 1, result.Message));
                    }
                    return Outcome.Fail(result.Message);
                }

            case CmdProjectAfterBrief:
                {
                    var result = ErpProjects.SendFromQueue(db, row.Activity);
                    if (result.Success)
                        return Outcome.Ok(result.Message);
                    if (result.RetryLater)
                    {
                        var index = (int)row.Attempts;
                        if (index < ErpRetrySeconds.Length)
                            return Outcome.Retry(result.Message, TimeSpan.FromSeconds(ErpRetrySeconds[index]));
                        return Outcome.Fail(Texts.Format(App.Translations.Engine.GaveUpAfterAttempts, row.Attempts + 1, result.Message));
                    }
                    return Outcome.Fail(result.Message);
                }

            case CmdTwilioRecording:
                {
                    var activity = row.Activity;
                    if (activity == null)
                        return Outcome.Fail(App.Translations.Engine.ActivityLongerExists);

                    var result = TwilioRecordings.Fetch(db, activity, payload.CallSid ?? activity.VoipCallId);
                    if (result.Success)
                        return Outcome.Ok(result.Message);

                    if (result.RetryLater)
                    {
                        var index = (int)row.Attempts;
                        if (index < TwilioRecordingRetrySeconds.Length)
                            return Outcome.Retry(result.Message, TimeSpan.FromSeconds(TwilioRecordingRetrySeconds[index]));

                        TwilioRecordings.GiveUp(db, activity, result.Message);
                        return Outcome.Fail(Texts.Format(App.Translations.Engine.GaveUpAfterAttempts, row.Attempts + 1, result.Message));
                    }

                    return Outcome.Fail(result.Message);
                }

            default:
                return Outcome.Fail(Texts.Format(App.Translations.Engine.DispatcherDoesKnowCommand, row.Name));
        }
    }

    private static Outcome ExecuteDocument(AppDatabase db, EngineRun row)
    {
        if (row.Document == null)
            return Outcome.Ok(Texts.Format(App.Translations.Engine.SkippedPrefix, "the document no longer exists"));
        switch (DocumentFill.Run(db, row.Document, out var message))
        {
            case DocumentFill.Result.Done: return Outcome.Ok(message);
            case DocumentFill.Result.Waiting: return Outcome.Wait(message);
            case DocumentFill.Result.Skipped: return Outcome.Ok(Texts.Format(App.Translations.Engine.SkippedPrefix, message));
            default: return Outcome.Fail(message);
        }
    }

    private static Outcome ExecuteStep(AppDatabase db, EngineRun row)
    {
        var activity = row.Activity;
        if (activity == null)
            return Outcome.Fail(App.Translations.Engine.ActivityLongerExists);

        if (ActivityUtils.IsCancelled(activity))
            return Outcome.Ok(App.Translations.Engine.SkippedActivityCancelled);

        var payload = ParsePayload(row.Payload);
        var result = StepRunner.Run(db, activity, force: payload.Force);

        switch (result.Outcome)
        {
            case StepRunner.StepOutcome.Completed:

                AiOwnership.Release(db, activity, "the step is done");
                AfterStepCompleted(db, activity);
                return Outcome.Ok(string.IsNullOrWhiteSpace(result.Message) ? "completed" : result.Message);
            case StepRunner.StepOutcome.Waiting:
                return Outcome.Wait(result.Message);
            case StepRunner.StepOutcome.Skipped:

                AiOwnership.Release(db, activity, "the engine has nothing to write: " + result.Message);
                return Outcome.Ok(Texts.Format(App.Translations.Engine.SkippedPrefix, result.Message));
            case StepRunner.StepOutcome.RetryLater:
                {

                    var index = (int)row.Attempts - 1;
                    if (index >= 0 && index < ErpRetrySeconds.Length)
                        return Outcome.Retry(result.Message, TimeSpan.FromSeconds(ErpRetrySeconds[index]));
                    return Outcome.Fail(Texts.Format(App.Translations.Engine.GaveUpAfterAttempts5, row.Attempts, result.Message));
                }
            case StepRunner.StepOutcome.Failed:
                return Outcome.Fail(result.Message);
            default:
                return Outcome.Ok(Texts.Format(App.Translations.Engine.NotAStepPrefix, result.Message));
        }
    }

    private static Outcome ExecuteAudio(AppDatabase db, EngineRun row)
    {
        var call = row.Activity;
        if (call == null)
            return Outcome.Fail(App.Translations.Engine.ActivityLongerExists);

        if (ActivityUtils.IsCancelled(call))
            return Outcome.Ok(App.Translations.Engine.SkippedActivityCancelled);

        var payload = ParsePayload(row.Payload);
        var force = payload.Force;
        CallEvidenceRunner.RunResult result;
        switch (row.Name)
        {
            case OpTranscribe: result = CallEvidenceRunner.Transcribe(db, call, force, payload.UseBackup); break;
            case OpCallSummary: result = CallEvidenceRunner.Summarize(db, call, force); break;
            case OpCallCommitments: result = CallEvidenceRunner.ExtractCommitments(db, call, force); break;
            case OpCallCriteria: result = CallEvidenceRunner.ExtractCriteria(db, call, force); break;
            default: return Outcome.Fail(Texts.Format(App.Translations.Engine.DispatcherDoesKnowCallEvidence, row.Name));
        }

        switch (result.Outcome)
        {
            case CallEvidenceRunner.Outcome.Done: return Outcome.Ok(result.Message);
            case CallEvidenceRunner.Outcome.Skipped: return Outcome.Ok(Texts.Format(App.Translations.Engine.SkippedPrefix, result.Message));
            case CallEvidenceRunner.Outcome.Waiting: return Outcome.Wait(result.Message);
            default:
                if (row.Name == OpTranscribe)
                    ScheduleFirefliesSummaryFallback(db, row, call, result.Message);
                return Outcome.Fail(result.Message);
        }
    }

    private static void ScheduleFirefliesSummaryFallback(AppDatabase db, EngineRun row, Activity call, string error)
    {
        try
        {
            if (row.Attempts < ActivityRecovery.MaxRecoveryAttemptsFor(call) && !ActivityRecovery.IsPermanentFailure(error))
                return;

            var meetingId = FirefliesUtils.LooksLikeFirefliesId(call.MeetingId)
                ? call.MeetingId
                : FirefliesUtils.FindMeetingIdForActivity(db, call);
            if (string.IsNullOrWhiteSpace(meetingId))
                return;

            var fallback = ScheduleCommand(db, CmdGetSummaryFromFireflies,
                FirefliesPayload(meetingId, call, ActivityUtils.SafeAssignedTo(call), asEvidence: true),
                DateTime.Now, call, $"{call.Name} (Fireflies summary instead of the failed transcript)");
            if (fallback != null)
                App.Log.Warning($"EngineQueue: the transcript of '{call.Name}' failed on attempt {row.Attempts} - "
                    + $"importing the Fireflies summary of meeting {meetingId} as its evidence instead.");
        }
        catch (Exception ex)
        {
            App.Log.Warning($"EngineQueue: could not schedule the Fireflies summary fallback for '{call.Name}': {ex.Message}");
        }
    }

    private static void AfterStepCompleted(AppDatabase db, Activity activity)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(activity.ActivitySummary))
            {
                foreach (var child in ActivityChain.ChildStepsOf(db, activity))
                    EnqueueStep(db, child);
                DocumentFill.WakeWaiting(db, activity);
            }
        }
        catch (Exception ex)
        {
            App.Log.Error($"EngineQueue: the chain after '{activity.Name}' could not be queued", ex);
        }
    }

    private static string DescribeSourceWait(Activity activity)
    {
        Activity prev = null;
        try { prev = activity?.PreviousActivity; }
        catch (Exception) {   }

        if (prev == null)
            return "the previous activity is not evaluated yet";

        if (ActivityStatus.IsCompletedState(prev.ActivityState))
            return $"'{prev.Name}' is finished but not evaluated - it has no summary to write from";

        var planned = prev.PlannedTo;
        if (planned.HasValue && planned.Value > DateTime.Now)
            return $"'{prev.Name}' is planned for {planned.Value:d. M. yyyy} and has not happened yet";

        return $"'{prev.Name}' is not evaluated yet";
    }

    private static Outcome ExecuteDescribe(AppDatabase db, EngineRun row)
    {
        var activity = row.Activity;
        if (activity == null)
            return Outcome.Fail(App.Translations.Engine.ActivityLongerExists);

        if (ActivityUtils.IsCancelled(activity))
            return Outcome.Ok(App.Translations.Engine.SkippedActivityCancelled);

        if (ActivityStatus.IsFinished(activity.ActivityState))
        {
            activity.WaitingForPreviousActivity = false;
            Save(db, $"release of the wait on finished '{activity.Name}'");
            return Outcome.Ok(App.Translations.Engine.SkippedActivityAlreadyFinished);
        }

        switch (row.Name)
        {
            case OpAiEnrichActivityDescription:
                {

                    switch (ScriptPersonalization.Enrich(db, activity))
                    {
                        case ScriptPersonalization.EnrichOutcome.Written:

                            EmailUtils.TryAutoSend(db, activity);

                            ErpProjects.QueueAfterBrief(db, activity);
                            return Outcome.Ok(App.Translations.Engine.DescriptionWritten);
                        case ScriptPersonalization.EnrichOutcome.Parked:
                            return Outcome.Ok(ParkedPrefix + DescribeSourceWait(activity));
                        case ScriptPersonalization.EnrichOutcome.Failed:

                            return Outcome.Fail(string.IsNullOrWhiteSpace(activity.ErrorMessage)
                                ? "The personalization failed (see the log)."
                                : activity.ErrorMessage);
                        default:

                            ErpProjects.QueueAfterBrief(db, activity);
                            return Outcome.Ok(App.Translations.Engine.NothingWrite);
                    }
                }
            case OpGenerateLossWinReason:
                {
                    var written = LossWinReason.GenerateLossWinReason(db, activity);
                    if (written)
                    {
                        AiOwnership.Release(db, activity, App.Translations.Engine.LossWinReasonWritten);
                        return Outcome.Ok(App.Translations.Engine.LossWinReasonWritten);
                    }
                    if (activity.WaitingForPreviousActivity)
                        return Outcome.Ok(ParkedPrefix + DescribeSourceWait(activity));
                    AiOwnership.Release(db, activity, App.Translations.Engine.NothingWriteDealDecided);
                    return Outcome.Ok(App.Translations.Engine.NothingWriteDealDecided);
                }
            default:
                return Outcome.Fail(Texts.Format(App.Translations.Engine.DispatcherDoesKnowDescribeOperation, row.Name));
        }
    }

    public static void Tick(AppDatabase db)
    {
        if (db == null)
            return;

        var swept = SweepStale(db);

        var purged = PurgeUnrunnable(db);
        var rechecked = RecheckWaiting(db);
        var retried = RetryFailed(db);
        var pruned = Prune(db);

        try
        {
            ActivityRecovery.RecoverStuckActivities(db);
        }
        catch (Exception ex)
        {
            App.Log.Error("EngineQueue.Tick: RecoverStuckActivities failed", ex);
        }

        try { DocumentFill.AdoptForgotten(db); }
        catch (Exception ex) { App.Log.Error("EngineQueue.Tick: adopting the forgotten documents failed", ex); }

        var handedOver = AiOwnership.ReleaseAbandoned(db);

        var now = DateTime.Now;
        var due = db.EngineRunSet.Count(r => r.State == Queued && r.RunAt <= now);
        Note($"swept {swept}, dropped {purged} hopeless, re-queued {rechecked} waiting, retried {retried}, "
            + $"pruned {pruned}, handed over {handedOver} AI activit{(handedOver == 1 ? "y" : "ies")}, {due} due in the queue");

        if (purged > 0)
            App.Log.Info($"EngineQueue.Tick: {purged} waiting row(s) dropped as unrunnable.");
        if (due > 0)
            Wake();

        if (db.EngineRunSet.Any(r => r.State == Queued && r.RunAt <= now && (r.Kind == KindResearch || r.Kind == KindGenerate)))
            WakeResearch();
    }

    public static int StaleAfterMinutes(string kind)
        => kind == KindAudio ? AudioStaleAfterMinutes
            : kind == KindStep || kind == KindDocument || kind == KindDescribe || kind == KindAi || kind == KindEvidence || kind == KindResearch || kind == KindGenerate
                ? ActivityStatus.AiStaleAfterMinutes
                : StaleAfterMinutesLong;

    public static bool HasLiveRun(AppDatabase db, Activity activity)
    {
        if (db == null || activity == null)
            return false;
        try
        {
            var now = DateTime.Now;
            return db.EngineRunSet
                .Where(r => r.Activity == activity && r.State == Running)
                .ToList()
                .Any(r => (now - (r.StartedAt ?? r.DateCreated)).TotalMinutes < StaleAfterMinutes(r.Kind));
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static int RecoverAfterRestart(AppDatabase db)
    {
        if (db == null || Interlocked.Exchange(ref restartRecovered, 1) == 1)
            return 0;
        try
        {
            return RecoverInterruptedRuns(db, ProcessStartedAt);
        }
        catch (Exception ex)
        {
            App.Log.Error("EngineQueue.RecoverAfterRestart failed - SweepStale remains the fallback", ex);
            return 0;
        }
    }

    internal static int RecoverInterruptedRuns(AppDatabase db, DateTime processStartedAt)
    {
        var now = DateTime.Now;
        var interrupted = db.EngineRunSet.Where(r => r.State == Running).ToList()
            .Where(r => (r.StartedAt ?? r.DateCreated) < processStartedAt)
            .ToList();

        var resumed = 0;
        foreach (var row in interrupted)
        {
            var startedAt = row.StartedAt ?? row.DateCreated;
            row.State = Failed;
            row.Error = ProcessStoppedError;

            row.FinishedAt = row.Kind == KindScheduled ? startedAt : now;
            if (!Save(db, $"restart close of {row.Kind}/{row.Name}"))
                continue;

            Activity activity = null;
            try { activity = row.Activity; } catch (Exception) {   }

            var document = row.Kind == KindDocument ? row.Document : null;
            var resumable = row.Kind == KindDocument
                ? DocumentFill.WhyNotRun(document) == null
                : (row.Kind == KindStep || row.Kind == KindDescribe || row.Kind == KindAudio)
                    && activity != null && !ActivityUtils.IsCancelled(activity);
            if (!resumable)
            {
                App.Log.Warning($"EngineQueue: {row.Kind}/{row.Name} ('{row.Detail}') was RUNNING since {startedAt:g} "
                    + "when the application restarted - closed as FAILED.");
                continue;
            }

            var again = Enqueue(db, row.Kind, row.Name, activity, row.Payload, now, row.Detail,
                attempts: Math.Max(0, row.Attempts - 1), document: document);
            if (again == null)
                continue;
            again.Reason = Texts.In(RunTenant(db, activity, document), () => App.Translations.Engine.ResumedAfterRestart);
            Save(db, "reason of a resumed row");
            resumed++;
            App.Log.Warning($"EngineQueue: {row.Kind}/{row.Name} on '{row.Detail}' was interrupted by the restart "
                + $"(running since {startedAt:g}) - queued again.");
        }

        if (resumed > 0)
            Wake();
        return resumed;
    }

    private static int SweepStale(AppDatabase db)
    {
        var now = DateTime.Now;
        var me = Current.Value?.Id;
        var running = db.EngineRunSet.Where(r => r.State == Running).ToList();
        var swept = 0;

        foreach (var row in running)
        {
            if (me.HasValue && row.Id == me.Value)
                continue;
            var startedAt = row.StartedAt ?? row.DateCreated;
            if ((now - startedAt).TotalMinutes < StaleAfterMinutes(row.Kind))
                continue;

            row.State = Failed;
            row.FinishedAt = now;
            row.Error = ProcessStoppedError;
            if (Save(db, $"sweep of {row.Kind}/{row.Name}"))
            {
                swept++;
                App.Log.Warning($"EngineQueue: {row.Kind}/{row.Name} ('{row.Detail}') was RUNNING since {startedAt:g} "
                    + "and its process is gone - closed as FAILED.");
            }
        }

        return swept;
    }

    public const int WaitingGiveUpHours = 24;

    private static string HopelessReason(AppDatabase db, EngineRun row, Activity activity, bool allowAgeCap)
    {
        if (row.Kind == KindDocument)
        {
            var over = DocumentFill.WhyNotRun(row.Document);
            if (over != null)
                return over;

            var source = row.Document.SourceActivity;
            if (source != null && !ActivityStatus.IsCompletedState(source.ActivityState) && source.PlannedTo > DateTime.Now)
                return null;
            return allowAgeCap && (DateTime.Now - (row.FinishedAt ?? row.DateCreated)).TotalHours >= WaitingGiveUpHours
                ? $"nothing arrived in {WaitingGiveUpHours} hours" : null;
        }

        if (activity == null)
            return "the activity no longer exists";
        if (ActivityUtils.IsCancelled(activity))
            return "the activity was cancelled";

        if (row.Kind != KindAudio && ActivityStatus.IsFinished(activity.ActivityState))
            return "the activity is already finished";

        try
        {
            if (row.Kind == KindStep && activity.Deal == null
                && StepRunner.RequiresDeal(activity.DefaultActivity))
                return "the step writes to the deal description and the activity has no deal";
        }
        catch (Exception) {   }

        Activity prev = null;
        try { prev = activity.PreviousActivity; }
        catch (Exception) {   }

        if (prev != null && !ActivityStatus.IsCompletedState(prev.ActivityState)
            && prev.PlannedTo.HasValue && prev.PlannedTo.Value > DateTime.Now)
            return null;

        var since = row.FinishedAt ?? row.DateCreated;
        if (allowAgeCap && (DateTime.Now - since).TotalHours >= WaitingGiveUpHours)
            return $"nothing arrived in {WaitingGiveUpHours} hours";

        return null;
    }

    public static int PurgeUnrunnable(AppDatabase db)
    {
        if (db == null)
            return 0;

        var rows = db.EngineRunSet.Where(r => r.State == Waiting || r.State == Failed).ToList();
        var purged = 0;

        foreach (var row in rows)
        {
            try
            {
                Activity activity = null;
                try { activity = row.Activity; } catch (Exception) {   }

                var why = HopelessReason(db, row, activity, allowAgeCap: row.State == Waiting);
                if (why == null)
                    continue;

                if (row.State == Failed)
                {
                    row.State = Cancelled;
                    row.FinishedAt = DateTime.Now;
                    row.Reason = why;
                    if (!Save(db, $"purge of a failed {row.Kind}/{row.Name}"))
                        continue;
                }
                else if (!Cancel(db, row, why))
                {
                    continue;
                }
                purged++;

                if (activity != null && activity.WaitingForPreviousActivity
                    && (ActivityUtils.IsCancelled(activity) || ActivityStatus.IsFinished(activity.ActivityState)))
                {
                    activity.WaitingForPreviousActivity = false;
                    Save(db, $"release of the wait on '{activity.Name}'");
                }

                App.Log.Info($"EngineQueue: {row.Kind}/{row.Name} on "
                    + $"'{activity?.Name ?? "?"}' dropped - {why}.");
            }
            catch (Exception ex)
            {
                App.Log.Warning($"EngineQueue: could not purge run {row.Kind}/{row.Name}: {ex.Message}");
            }
        }

        return purged;
    }

    private static int RecheckWaiting(AppDatabase db)
    {
        var waiting = db.EngineRunSet
            .Where(r => r.State == Waiting)
            .ToList()
            .OrderBy(r => r.FinishedAt ?? r.DateCreated)
            .Take(RecheckBatchSize)
            .ToList();
        var requeued = 0;

        foreach (var row in waiting)
        {
            try
            {
                if (row.Kind == KindDocument)
                {
                    var why = DocumentFill.WhyNotRun(row.Document);
                    if (why != null)
                    {
                        Cancel(db, row, why);
                        continue;
                    }
                    if (DocumentFill.LiveWaitReason(db, row.Document) != null)
                        continue;
                    if (EnqueueDocument(db, row.Document) != null)
                        requeued++;
                    continue;
                }

                var activity = row.Activity;

                if (activity == null)
                {
                    Cancel(db, row, "the activity no longer exists");
                    continue;
                }

                if (row.Kind == KindStep)
                {
                    var live = StepRunner.LiveWaitReason(db, activity);
                    if (live != null)
                    {

                        if (row.Reason != live)
                        {
                            row.Reason = live;
                            Save(db, $"reason of a waiting {row.Kind}/{row.Name}");
                        }
                        continue;
                    }
                }
                if (row.Kind == KindAudio && row.Name == OpTranscribe && !ActivityEvidence.HasAnyRecording(db, activity))
                {

                    var why = ActivityStatus.DescribeMissingEvidence(db, activity);
                    if (row.Reason != why)
                    {
                        row.Reason = why;
                        Save(db, $"reason of a waiting {row.Kind}/{row.Name}");
                    }
                    continue;
                }
                if (row.Kind == KindAudio && (row.Name == OpCallSummary || row.Name == OpCallCommitments || row.Name == OpCallCriteria) && !ActivityEvidence.HasCallEvidence(db, activity))
                    continue;

                row.State = Queued;
                row.RunAt = DateTime.Now;
                row.Reason = Texts.In(row.Tenant ?? RunTenant(db, row.Activity), () => App.Translations.Engine.InputArrivedRequeued);
                if (Save(db, $"re-queue of a waiting {row.Kind}/{row.Name}"))
                    requeued++;
            }
            catch (Exception ex)
            {
                App.Log.Warning($"EngineQueue: could not re-check waiting run {row.Kind}/{row.Name}: {ex.Message}");
            }
        }

        return requeued;
    }

    public const int RetryHorizonDays = 2;

    public static bool RetryPending(EngineRun row, Activity activity, DateTime now)
        => row != null && row.State == Failed
           && (row.Kind == KindStep || row.Kind == KindDescribe || row.Kind == KindAudio)
           && row.FinishedAt.HasValue && row.FinishedAt.Value >= now.AddDays(-RetryHorizonDays)
           && activity != null && !ActivityUtils.IsCancelled(activity)
           && row.Attempts < ActivityRecovery.MaxRecoveryAttemptsFor(activity)
           && !ActivityRecovery.IsPermanentFailure(row.Error);

    public static bool RetryPending(EngineRun row, GeneratedDocument document, DateTime now)
        => row != null && row.State == Failed && row.Kind == KindDocument
           && row.FinishedAt.HasValue && row.FinishedAt.Value >= now.AddDays(-RetryHorizonDays)
           && DocumentFill.WhyNotRun(document) == null
           && row.Attempts < ActivityRecovery.MaxRecoveryAttemptsFor(document.ErrorMessage)
           && !ActivityRecovery.IsPermanentFailure(row.Error);

    public static DateTime RetryDueAt(EngineRun row)
        => (row.FinishedAt ?? row.DateCreated).AddMinutes(ActivityRecovery.RecoveryRetryAfterMinutes);

    private static int RetryFailed(AppDatabase db)
    {
        var now = DateTime.Now;
        var retryBefore = now.AddMinutes(-ActivityRecovery.RecoveryRetryAfterMinutes);
        var horizon = now.AddDays(-RetryHorizonDays);
        var candidates = db.EngineRunSet
            .Where(r => r.State == Failed && (r.Kind == KindStep || r.Kind == KindDescribe || r.Kind == KindAudio || r.Kind == KindDocument)
                        && r.FinishedAt != null && r.FinishedAt <= retryBefore && r.FinishedAt >= horizon)
            .ToList();
        var retried = 0;

        foreach (var row in candidates)
        {
            try
            {
                if (row.Kind == KindDocument)
                {
                    var document = row.Document;
                    if (!RetryPending(row, document, now) || NewestDocumentRun(db, document)?.Id != row.Id)
                        continue;
                    if (EnqueueDocument(db, document, attempts: row.Attempts) != null)
                        retried++;
                    continue;
                }

                var activity = row.Activity;

                if (!RetryPending(row, activity, now))
                    continue;

                var cap = ActivityRecovery.MaxRecoveryAttemptsFor(activity);

                var finishedAt = row.FinishedAt.Value;
                var superseded = db.EngineRunSet.Any(r => r.Id != row.Id && r.Activity == activity && r.Kind == row.Kind
                                                          && r.Name == row.Name && r.DateCreated >= finishedAt);
                if (superseded)
                    continue;

                var again = Enqueue(db, row.Kind, row.Name, activity, row.Payload, now, row.Detail, attempts: row.Attempts);
                if (again == null)
                    continue;

                again.Reason = Shorten(Texts.In(RunTenant(db, activity), () => App.Translations.Engine.RetryOfAfter, row.Attempts + 1, cap, row.Error), 1000);
                Save(db, "reason of a retry row");
                retried++;
                App.Log.Info($"EngineQueue: '{activity.Name}' ({row.Name}) failed on attempt {row.Attempts} of {cap} - queued again.");
            }
            catch (Exception ex)
            {
                App.Log.Warning($"EngineQueue: could not retry run {row.Kind}/{row.Name}: {ex.Message}");
            }
        }

        return retried;
    }

    private static int Prune(AppDatabase db)
    {
        var cutoff = DateTime.Now.AddDays(-RetentionDays);
        var old = db.EngineRunSet
            .Where(r => (r.State == Done || r.State == Failed || r.State == Cancelled) && r.FinishedAt != null && r.FinishedAt < cutoff)
            .ToList();
        if (old.Count == 0)
            return 0;

        foreach (var row in old)
            db.EngineRunSet.Delete(row);

        return Save(db, "prune of engine history") ? old.Count : 0;
    }

    private static Activity ActivityOf(AppDatabase db, CommandPayload payload)
    {
        if (payload?.ActivityId == null)
            return null;
        var id = payload.ActivityId.Value;
        return db.ActivitySet.FirstOrDefault(a => a.Id == id);
    }

    private static AppUser UserOf(AppDatabase db, CommandPayload payload)
    {
        if (payload?.UserId == null)
            return null;
        var id = payload.UserId.Value;
        return db.AppUserSet.FirstOrDefault(u => u.Id == id);
    }

    private static bool Save(AppDatabase db, string what)
    {
        try
        {
            db.SaveChangesWithoutEventPropagation();
            return true;
        }
        catch (Exception ex)
        {
            App.Log.Warning($"EngineQueue: {what} could not be saved: {ex.Message}");
            return false;
        }
    }

    private static string Shorten(string text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var single = text.Replace("\r", " ").Replace("\n", " ");
        return single.Length <= max ? single : single.Substring(0, max - 3) + "...";
    }
}
