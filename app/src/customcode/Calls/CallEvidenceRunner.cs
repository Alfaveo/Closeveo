namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

public static class CallEvidenceRunner
{
    public enum Outcome { Done, Skipped, Waiting, Failed }

    public sealed class RunResult
    {
        public Outcome Outcome { get; private set; }
        public string Message { get; private set; }

        public static RunResult Done(string m) => new RunResult { Outcome = Outcome.Done, Message = m ?? "" };
        public static RunResult Skipped(string m) => new RunResult { Outcome = Outcome.Skipped, Message = m ?? "" };
        public static RunResult Waiting(string m) => new RunResult { Outcome = Outcome.Waiting, Message = m ?? "" };
        public static RunResult Failed(string m) => new RunResult { Outcome = Outcome.Failed, Message = m ?? "" };

        public override string ToString() => $"{Outcome}: {Message}";
    }

    public static bool IsCall(Activity a) =>
        a != null && (a.Type == ActivityType.PhoneCall || a.Type == ActivityType.Meeting);

    internal const string FailurePrefix = "The call evidence could not be produced: ";

    internal const string TruncatedMessage = "The transcript is INCOMPLETE (the model hit its output limit or stopped "
        + "before the end of the recording), so the summary and the assessment only see part of the call. Attach "
        + "the recording again to re-run the transcript; if it repeats, convert the recording to MP3 so it can be "
        + "split automatically.";

    internal const string RefusedPartMessage = "The transcript is INCOMPLETE: the model refused to transcribe part of the "
        + "recording (content filter). The gap is marked in the transcript; fill it in by hand if it matters. "
        + "Attaching the recording again will not help.";

    internal sealed class Stamp
    {
        [JsonPropertyName("v")] public int Version { get; set; } = 1;
        [JsonPropertyName("t")] public string Transcript { get; set; } = "";
        [JsonPropertyName("s")] public string Summary { get; set; } = "";
        [JsonPropertyName("so")] public string SummaryOutput { get; set; } = "";
        [JsonPropertyName("c")] public string Commitments { get; set; } = "";

        [JsonPropertyName("k")] public string Criteria { get; set; } = "";
    }

    internal static Stamp ReadStamp(Activity call)
    {
        var json = call?.EvidenceStamp;
        if (string.IsNullOrWhiteSpace(json))
            return new Stamp();
        try
        {
            return JsonSerializer.Deserialize<Stamp>(json) ?? new Stamp();
        }
        catch (Exception ex)
        {
            App.Log.Warning($"CallEvidenceRunner: the evidence stamp of '{call?.Name}' is not readable ({ex.Message}); treating it as empty.");
            return new Stamp();
        }
    }

    private static void WriteStamp(Activity call, Stamp stamp) =>
        call.EvidenceStamp = JsonSerializer.Serialize(stamp);

    internal static string TranscriptFingerprint(Jetveo.Runtime.Api.Documents.IDocumentRevision revision) =>
        StepRunner.Fingerprint(EngineQueue.OpTranscribe, $"audio:{revision.Id}:{revision.RevisionNumber}:{revision.FileName}");

    internal static string SummaryFingerprint(string transcript) =>
        StepRunner.Fingerprint(EngineQueue.OpCallSummary, transcript);

    internal static string CommitmentsFingerprint(string evidence) =>
        StepRunner.Fingerprint(EngineQueue.OpCallCommitments, evidence);

    internal static string SummaryTextFingerprint(string html) =>
        StepRunner.Fingerprint("summary-text", ActivityEvidence.PlainText(html));

    public static RunResult Transcribe(AppDatabase db, Activity call, bool force = false, bool useBackup = false)
    {
        if (!IsCall(call))
            return RunResult.Failed(Texts.Format(App.Translations.Calls.EvNotCallNoRecording, call?.Name));
        if (ActivityUtils.IsCancelled(call))
            return RunResult.Skipped(App.Translations.Calls.EvCallCancelled);

        lock (StepRunner.GateOf(call))
        {
            Refresh(db, call);

            var revision = StepRunner.RevisionResolver(call);
            if (revision == null)
                return RunResult.Waiting(ActivityStatus.DescribeMissingEvidence(db, call));

            var fingerprint = TranscriptFingerprint(revision);
            if (!force && !string.IsNullOrWhiteSpace(call.AudioTranscript) && ReadStamp(call).Transcript == fingerprint)
                return RunResult.Skipped(App.Translations.Calls.EvAlreadyTranscribed);

            Transcription.AudioResult result;
            try
            {
                var prompt = PromptLookup.Require(db, DefaultPromptFor.TRANSCRIPT, ProductOf(call), App.Translations.Engine.LintPurposeTranscript);
                result = Transcription.TranscribeRecording(db, call, revision, prompt, useBackup);
            }
            catch (Exception ex)
            {
                ReportFailure(db, call, ex);
                return RunResult.Failed(ex.Message);
            }

            var written = SaveOnCall(db, call, target =>
            {

                target.AudioTranscript = ActivityEvidence.MergeTranscriptWithExistingEvidence(target.AudioTranscript, result.Text);
                var stamp = ReadStamp(target);
                stamp.Transcript = fingerprint;
                WriteStamp(target, stamp);
                target.ErrorMessage = !result.Truncated ? WithoutOwnMessages(target.ErrorMessage)
                    : result.FinishReason == Transcription.AudioResult.FinishRefused ? App.Translations.Calls.TranscriptRefusedPart
                    : App.Translations.Calls.TranscriptTruncated;
            }, "transcript");

            if (!written)
                return RunResult.Failed(App.Translations.Calls.EvTranscriptNotSaved);
        }

        AfterTranscript(db, call);
        return RunResult.Done(App.Translations.Calls.EvTranscriptWritten);
    }

    public static bool HasTranscriptBackup(AppDatabase db, Activity call) =>
        !string.IsNullOrWhiteSpace(AiService.SafeAiModel(
            PromptLookup.Resolve(db, DefaultPromptFor.TRANSCRIPT, ProductOf(call)))?.BackupModel?.Model);

    internal static void AfterTranscript(AppDatabase db, Activity call)
    {
        ActivityChain.RefreshEvidenceReaders(db, call);
        CloseMissingRecordingTask(db, call);
        ActivityChain.EnsureEvidenceFollowers(db, call);
        EngineQueue.EnqueueAudio(db, call, EngineQueue.OpCallSummary);
    }

    public static RunResult Summarize(AppDatabase db, Activity call, bool force = false)
    {
        if (!IsCall(call))
            return RunResult.Failed(Texts.Format(App.Translations.Calls.EvNotCall, call?.Name));
        if (ActivityUtils.IsCancelled(call))
            return RunResult.Skipped(App.Translations.Calls.EvCallCancelled);

        lock (StepRunner.GateOf(call))
        {
            Refresh(db, call);

            var transcript = call.AudioTranscript;
            if (string.IsNullOrWhiteSpace(transcript))
                return RunResult.Waiting(App.Translations.Calls.NothingToSummarize);

            var fingerprint = SummaryFingerprint(transcript);
            var stamp = ReadStamp(call);
            var current = call.ActivitySummary;

            if (!force && !string.IsNullOrWhiteSpace(current))
            {
                if (stamp.Summary == fingerprint)
                    return RunResult.Skipped(App.Translations.Calls.EvSummaryAlready);

                if (string.IsNullOrWhiteSpace(stamp.SummaryOutput) || stamp.SummaryOutput != SummaryTextFingerprint(current))
                {
                    App.Log.Info($"CallEvidenceRunner: '{call.Name}' - the summary was written or edited by hand; "
                        + "a new transcript does not overwrite it (Process notes regenerates it on request).");
                    return RunResult.Skipped(App.Translations.Calls.EvSummaryByHand);
                }
            }

            string html;

            if (Transcription.IsNoConversation(transcript))
                html = HtmlUtils.AsActivityDocument(call, "<p>" + System.Net.WebUtility.HtmlEncode(App.Translations.Calls.NoConversationSummary) + "</p>");
            else
            try
            {
                var prompt = PromptLookup.Require(db, DefaultPromptFor.SUMMARY, ProductOf(call), App.Translations.Engine.LintPurposeSummary);

                var raw = ActivityAi.RunPromptTracked(db, call, prompt, transcript,
                    ActivityEvidence.EvidenceNoticeForText(db, transcript), "the call summary");
                if (string.IsNullOrWhiteSpace(raw))
                    throw new BusinessException(App.Translations.Calls.ModelReturnedEmptySummary);
                html = HtmlUtils.AsActivityDocument(call, HtmlUtils.EnsureHtml(raw));
            }
            catch (Exception ex)
            {
                ReportFailure(db, call, ex);
                return RunResult.Failed(ex.Message);
            }

            var written = SaveOnCall(db, call, target =>
            {
                target.ActivitySummary = html;
                var s = ReadStamp(target);
                s.Summary = fingerprint;
                s.SummaryOutput = SummaryTextFingerprint(html);
                WriteStamp(target, s);
                target.ErrorMessage = WithoutOwnMessages(target.ErrorMessage);
            }, "summary");

            if (!written)
                return RunResult.Failed(App.Translations.Calls.EvSummaryNotSaved);
        }

        AfterSummary(db, call);
        return RunResult.Done(App.Translations.Calls.EvSummaryWritten);
    }

    internal static void AfterSummary(AppDatabase db, Activity call)
    {
        EngineQueue.WakeDependents(db, call);
        ActivityChain.EnsureEvidenceFollowers(db, call);
        if (call?.Deal != null && !Transcription.IsNoConversation(call.AudioTranscript))
            EngineQueue.EnqueueAudio(db, call, EngineQueue.OpCallCommitments);
        if (call?.Deal != null && !Transcription.IsNoConversation(call.AudioTranscript) && StageCriteria.WantsExtraction(db, call.Deal))
            EngineQueue.EnqueueAudio(db, call, EngineQueue.OpCallCriteria);
    }

    public static RunResult ExtractCriteria(AppDatabase db, Activity call, bool force = false)
    {
        if (!IsCall(call))
            return RunResult.Failed(Texts.Format(App.Translations.Calls.EvNotCall, call?.Name));
        if (ActivityUtils.IsCancelled(call))
            return RunResult.Skipped(App.Translations.Calls.EvCallCancelled);
        if (call.Deal == null)
            return RunResult.Skipped("No deal on call.");
        if (Transcription.IsNoConversation(call.AudioTranscript))
            return RunResult.Skipped("No conversation on call.");

        lock (StepRunner.GateOf(call))
        {
            Refresh(db, call);

            var evidence = ActivityEvidence.PlainText(ActivityEvidence.CallEvidence(db, call) ?? "");
            if (string.IsNullOrWhiteSpace(evidence))
                return RunResult.Waiting(App.Translations.Calls.NothingToSummarize);

            var fingerprint = StepRunner.Fingerprint(EngineQueue.OpCallCriteria, call.Deal?.DealStage?.Code + "\n" + evidence);
            if (!force && ReadStamp(call).Criteria == fingerprint)
                return RunResult.Skipped("Stage criteria already read from this evidence.");

            try
            {
                var written = StageCriteria.ExtractFromActivity(db, call, CriterionSource.CALL, evidence);
                SaveOnCall(db, call, target =>
                {
                    var s = ReadStamp(target);
                    s.Criteria = fingerprint;
                    WriteStamp(target, s);
                }, "stage criteria");
                return RunResult.Done($"Stage criteria read ({written} written).");
            }
            catch (Exception ex)
            {
                App.Log.Warning($"CallEvidenceRunner.ExtractCriteria: '{call.Name}' failed ({ex.Message}).");
                return RunResult.Failed(ex.Message);
            }
        }
    }

    public static RunResult ExtractCommitments(AppDatabase db, Activity call, bool force = false)
    {
        if (!IsCall(call))
            return RunResult.Failed(Texts.Format(App.Translations.Calls.EvNotCall, call?.Name));
        if (ActivityUtils.IsCancelled(call))
            return RunResult.Skipped(App.Translations.Calls.EvCallCancelled);
        if (call.Deal == null)
            return RunResult.Skipped("No deal on call.");
        if (Transcription.IsNoConversation(call.AudioTranscript))
            return RunResult.Skipped("No conversation on call.");

        lock (StepRunner.GateOf(call))
        {
            Refresh(db, call);

            var evidence = ActivityEvidence.CallEvidence(db, call);
            if (string.IsNullOrWhiteSpace(evidence))
                return RunResult.Waiting(App.Translations.Calls.NothingToSummarize);
            if (evidence.Length < ActivityChain.ThinEvidenceChars && !ActivityEvidence.IsSalesNotes(evidence))
                return RunResult.Skipped("Call evidence too short for commitments.");

            var fingerprint = CommitmentsFingerprint(evidence);
            if (!force && ReadStamp(call).Commitments == fingerprint)
                return RunResult.Skipped("Commitments already extracted for this evidence.");

            var hasLegacyStep = db.ActivitySet.Where(a => a.PreviousActivity == call && a.ActivityState != ActivityState.CANCEL).ToList()
                .Any(a => StepRunner.IsCommitmentsStep(a.DefaultActivity));
            if (hasLegacyStep)
                return RunResult.Skipped("The call has its own commitments step.");

            var prompt = ResolveCommitmentsPrompt(db, call);
            if (prompt == null)
                return RunResult.Skipped("No active commitments prompt configured.");

            try
            {
                var outcome = StepRunner.ExecuteCommitmentsCore(db, call, call, prompt, evidence);
                SaveOnCall(db, call, target =>
                {
                    var s = ReadStamp(target);
                    s.Commitments = fingerprint;
                    WriteStamp(target, s);
                }, "commitments");
                App.Log.Info($"CallEvidenceRunner.ExtractCommitments: '{call.Name}' -> autoCreated={outcome.AutoCreated}, pendingProposals={outcome.Pending}.");
                return RunResult.Done($"Commitments extracted (created {outcome.AutoCreated}, proposed {outcome.Pending}).");
            }
            catch (Exception ex)
            {
                App.Log.Warning($"CallEvidenceRunner.ExtractCommitments: '{call.Name}' failed ({ex.Message}).");
                return RunResult.Failed(ex.Message);
            }
        }
    }

    private static PromptSetting ResolveCommitmentsPrompt(AppDatabase db, Activity call)
    {
        var tenant = call.Tenant ?? call.Deal?.Tenant;
        var templates = Scope.OfTenant(db, tenant, db.DefaultActivitySet)
            .Where(da => da.ImplicitStep && !da.Archived && da.StepOperation == StepOperation.AI_COMMITMENTS && da.OutputPrompt != null)
            .ToList()
            .Where(da => da.ImplicitAfterType != null && da.ImplicitAfterType.Any(t => t?.Id == call.Type.Id))
            .ToList();
        if (templates.Count == 0)
            return null;

        var product = ProductFamilyUtils.SelectedProduct(call) ?? ProductOf(call);
        if (product != null)
        {
            var lineage = ProductFamilyUtils.Lineage(product);
            var matched = templates
                .Where(da => da.Product != null && lineage.Any(p => p.Id == da.Product.Id))
                .OrderBy(da => lineage.FindIndex(p => p.Id == da.Product.Id))
                .Select(da => PromptLookup.Live(da.OutputPrompt))
                .FirstOrDefault(p => p != null && !string.IsNullOrWhiteSpace(p.Prompt));
            if (matched != null)
                return matched;
        }

        return templates
            .Where(da => da.Product == null)
            .Select(da => PromptLookup.Live(da.OutputPrompt))
            .FirstOrDefault(p => p != null && !string.IsNullOrWhiteSpace(p.Prompt));
    }

    public static RunResult ProcessNotes(AppDatabase db, Activity call)
    {
        if (!IsCall(call))
            return RunResult.Failed(Texts.Format(App.Translations.Calls.EvNotCallEvidence, call?.Name));
        if (ActivityUtils.IsCancelled(call))
            return RunResult.Skipped(App.Translations.Calls.EvActivityCancelled);

        var notes = ActivityEvidence.ExtractRepAdditions(call, out var refusal);
        if (notes == null)
        {
            SaveOnCall(db, call, target => target.ErrorMessage = refusal, "refusal of the notes");
            return RunResult.Failed(refusal);
        }

        var document = ActivityEvidence.AsSalesNotesDocument(call, notes);
        var written = SaveOnCall(db, call, target =>
        {
            target.AudioTranscript = ActivityEvidence.MergeNotesIntoEvidence(target.AudioTranscript, document);
            target.ErrorMessage = WithoutOwnMessages(target.ErrorMessage);
        }, "processed notes");
        if (!written)
            return RunResult.Failed(App.Translations.Calls.EvNotesNotSaved);

        App.Log.Info($"CallEvidenceRunner: '{call.Name}' - notes ({notes.Length} chars) are now the evidence of the call.");

        ActivityChain.RefreshEvidenceReaders(db, call);
        CloseMissingRecordingTask(db, call);
        ActivityChain.EnsureEvidenceFollowers(db, call);
        AwaitNotesForLossWinReason(db, call);

        EngineQueue.EnqueueAudio(db, call, EngineQueue.OpCallSummary, force: true);
        return RunResult.Done(App.Translations.Calls.EvNotesProcessed);
    }

    private static void AwaitNotesForLossWinReason(AppDatabase db, Activity call)
    {
        if (call.Deal != null && !string.IsNullOrWhiteSpace(call.Deal.ReasonForLossOrWin))
            return;
        var tasks = db.ActivitySet
            .Where(a => a.PreviousActivity == call && a.ActivityState == ActivityState.NEW && !a.WaitingForPreviousActivity)
            .ToList()
            .Where(a => EngineQueue.DescribeOperationFor(a) == EngineQueue.OpGenerateLossWinReason)
            .ToList();
        foreach (var task in tasks)
            task.WaitingForPreviousActivity = true;
        if (tasks.Count > 0)
        {
            db.SaveChanges();
            App.Log.Info($"CallEvidenceRunner: '{call.Name}' - {tasks.Count} loss/win task(s) wait for the summary of the notes.");
        }
    }

    internal static void VoidEvidence(Activity call, List<string> cleared)
    {
        if (!string.IsNullOrWhiteSpace(call.AudioTranscript)) cleared.Add("transcript");
        if (!string.IsNullOrWhiteSpace(call.ActivitySummary)) cleared.Add("summary");

        call.AudioTranscript = "";
        call.ActivitySummary = "";
        call.EvidenceStamp = "";
    }

    internal const string MissingRecordingTaskPrefix = "Missing recording: ";

    private const string LegacyMissingRecordingTaskPrefix = "Chybí nahrávka: ";

    internal static bool IsMissingRecordingTaskName(string name) =>
        (name ?? "").StartsWith(MissingRecordingTaskPrefix, StringComparison.Ordinal)
        || (name ?? "").StartsWith(LegacyMissingRecordingTaskPrefix, StringComparison.Ordinal);

    private static bool MentionsMissingRecordingTask(string text) =>
        (text ?? "").Contains(MissingRecordingTaskPrefix) || (text ?? "").Contains(LegacyMissingRecordingTaskPrefix);

    public const decimal MinEvaluationMinutes = 3m;

    public static bool IsShortOrUnheldCall(Activity call)
    {
        if (call == null)
            return true;
        if (ActivityUtils.IsCancelled(call) || call.ActivityState == ActivityState.NORESPONSE)
            return true;
        if (OdorikCalls.IsMissedCall(call))
            return true;
        if (call.Duration > 0m && call.Duration < MinEvaluationMinutes)
            return true;
        if (call.PlannedTo.HasValue && call.PlannedEnd.HasValue)
        {
            var mins = (call.PlannedEnd.Value - call.PlannedTo.Value).TotalMinutes;
            if (mins > 0 && mins < (double)MinEvaluationMinutes)
                return true;
        }
        return false;
    }

    internal static bool EnsureMissingRecordingTask(AppDatabase db, Activity call, Func<string> why)
    {
        if (!IsCall(call) || IsShortOrUnheldCall(call) || !SmartActivityEngine.HasRecordingProviderFor(db, call) || ActivityEvidence.AwaitsNewRecording(db, call))
            return false;
        if (ActivityEvidence.HasAnyRecording(db, call) || ActivityEvidence.HasCallEvidence(db, call)
            || !string.IsNullOrWhiteSpace(call.ActivitySummary))
            return false;

        var exists = db.ActivitySet.Any(a => a.PreviousActivity == call
            && a.Type == ActivityType.Task
            && a.ActivityState != ActivityState.CANCEL
            && (a.Name.StartsWith(MissingRecordingTaskPrefix) || a.Name.StartsWith(LegacyMissingRecordingTaskPrefix)));
        if (exists)
            return false;

        using var language = Texts.For(call.Tenant ?? call.Deal?.Tenant);
        var when = call.PlannedTo.HasValue ? call.PlannedTo.Value.ToString("d. M. yyyy HH:mm") : "?";
        var reason = why?.Invoke() ?? "";
        var task = new Activity
        {
            Type = ActivityType.Task,
            Name = App.Translations.Calls.MissingRecordingPrefix + " " + call.Name,
            AssignedTo = ActivityUtils.SafeAssignedTo(call),
            PlannedTo = DateTime.Now,
            Deal = call.Deal,
            Contact = call.Contact,
            PreviousActivity = call,
            StepVisibility = StepVisibility.BUSINESS,
            Description = Texts.Format(App.Translations.Calls.MissingRecordingTask,
                System.Net.WebUtility.HtmlEncode(call.Name ?? ""), System.Net.WebUtility.HtmlEncode(when)),
        };
        task.ActivityState = ActivityState.NEW;
        db.ActivitySet.Add(task);

        call.ErrorMessage = ActivityStatus.NoticeMarker + " " + Texts.Format(App.Translations.Calls.RecordingNotArrived, reason, task.Name);

        db.SaveChangesWithoutEventPropagation();

        App.Log.Info($"CallEvidenceRunner: '{call.Name}' - no recording ({reason}); task '{task.Name}' created.");
        return true;
    }

    internal static void CloseMissingRecordingTask(AppDatabase db, Activity call)
    {
        if (call == null)
            return;

        try
        {
            var open = db.ActivitySet.Where(a => a.PreviousActivity == call
                    && a.Type == ActivityType.Task
                    && a.ActivityState == ActivityState.NEW)
                .ToList()
                .Where(a => IsMissingRecordingTaskName(a.Name))
                .ToList();

            var changed = false;
            foreach (var task in open)
            {
                if (!task.CanChangeState(ActivityState.CLOSE))
                    continue;
                task.ActivityState = ActivityState.CLOSE;
                changed = true;
            }

            if (ActivityStatus.HasNotice(call) && MentionsMissingRecordingTask(call.ErrorMessage))
            {
                call.ErrorMessage = "";
                changed = true;
            }

            if (changed)
                db.SaveChangesWithoutEventPropagation();
        }
        catch (Exception ex)
        {
            App.Log.Warning($"CallEvidenceRunner: could not close the missing-recording task of '{call.Name}' ({ex.Message}).");
        }
    }

    private static Product ProductOf(Activity call) => call?.Deal?.Product ?? call?.Product;

    private static void ReportFailure(AppDatabase db, Activity call, Exception ex)
    {
        App.Log.Error($"CallEvidenceRunner: '{call.Name}' failed", ex);
        var message = ActivityRecovery.AiFailureMessage(ex, App.Translations.Calls.EvidenceFailed + " " + ex.Message);
        SaveOnCall(db, call, target => target.ErrorMessage = message, "failure message");
    }

    private static string WithoutOwnMessages(string error)
    {
        var e = error ?? "";
        if (e.Contains(FailurePrefix) || e == TruncatedMessage || e == RefusedPartMessage || MentionsMissingRecordingTask(e)
            || Texts.ContainsAny(e, () => App.Translations.Calls.EvidenceFailed)
            || Texts.EqualsAny(e, () => App.Translations.Calls.TranscriptTruncated)
            || Texts.EqualsAny(e, () => App.Translations.Calls.TranscriptRefusedPart)
            || e.StartsWith(ActivityRecovery.RecordingLostMarker, StringComparison.Ordinal))
            return "";
        return e;
    }

    private static void Refresh(AppDatabase db, Activity call)
    {
        try
        {
            var fresh = db.ActivitySet.FirstOrDefault(a => a.Id == call.Id);
            if (fresh == null || ReferenceEquals(fresh, call))
                return;
            call.AudioTranscript = fresh.AudioTranscript;
            call.ActivitySummary = fresh.ActivitySummary;
            call.EvidenceStamp = fresh.EvidenceStamp;
        }
        catch (Exception ex)
        {
            App.Log.Warning($"CallEvidenceRunner: could not refresh '{call?.Name}' ({ex.Message}); using the caller's copy.");
        }
    }

    private static bool SaveOnCall(AppDatabase db, Activity call, Action<Activity> apply, string what)
    {
        var target = call;
        var ok = ConcurrentSave.Run(db,
            reload: () => { target = db.ActivitySet.FirstOrDefault(a => a.Id == call.Id) ?? call; },
            apply: () => { apply(target); return true; },
            what: $"{what} of '{call.Name}'");

        if (ok && !ReferenceEquals(target, call))
        {
            call.AudioTranscript = target.AudioTranscript;
            call.ActivitySummary = target.ActivitySummary;
            call.EvidenceStamp = target.EvidenceStamp;
            call.ErrorMessage = target.ErrorMessage;
        }
        return ok;
    }
}
