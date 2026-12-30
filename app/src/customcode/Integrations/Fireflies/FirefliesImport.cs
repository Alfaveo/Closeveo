namespace Closeveo;

using System;
using System.Linq;

public static class FirefliesImport
{

    private static readonly System.Net.Http.HttpClient AudioHttp = new System.Net.Http.HttpClient(
    new System.Net.Http.SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
    {
        Timeout = System.Threading.Timeout.InfiniteTimeSpan,
    };

    private static readonly TimeSpan AudioDownloadTimeout = TimeSpan.FromSeconds(100);

    public static FetchAttempt ImportAudio(AppDatabase db, string firefliesId, Activity target, AppUser user)
    {

        if (FirefliesUtils.CandidateTokens(db, user).Length == 0)
            return FetchAttempt.Fail(App.Translations.Integrations.MissingFirefliesToken);

        var activity = target == null ? null : db.ActivitySet.SingleOrDefault(x => x == target);
        if (activity == null)
            return FetchAttempt.Fail(App.Translations.Integrations.ActivityFound);

        if (ActivityEvidence.HasAnyRecording(db, activity))
            return FetchAttempt.Ok("Activity already has an audio recording");

        var variables = new { Id = firefliesId };

        try
        {
            var response = FirefliesUtils.ExecuteWithTokenFallback<FirefliesDto.SingleTranscript.DataResponse>(
                                                    db,
                                                    FirefliesQueries.GetSingleTranscriptAudio,
                                                    variables,
                                                    user,
            out _
                                                );

            var transcript = response?.Transcript;

            if (transcript?.Id == null)
                return FetchAttempt.Retry("Fireflies API returned null or empty transcript");

            if (string.IsNullOrWhiteSpace(transcript.AudioUrl))
                return FetchAttempt.Retry("Fireflies transcript does not contain audio URL yet");

            var noConversation = FirefliesUtils.NoConversationReason(transcript.MeetingInfo?.SilentMeeting, transcript.Speakers);
            if (noConversation != null)
            {
                var recorded = FirefliesUtils.RecordNoConversation(db, activity, noConversation);
                App.Log.Warning($"FirefliesImport: '{transcript.Title}' ({firefliesId}) for activity '{activity.Name}' has no conversation "
                    + $"({noConversation}) - the audio is not downloaded"
                    + (recorded ? "; recorded as a meeting without a conversation." : "; the activity already has evidence, left as it is."));
                return FetchAttempt.Ok($"No conversation ({noConversation}) - no audio imported: {transcript.Title}");
            }

            byte[] audio;
            using (var cts = new System.Threading.CancellationTokenSource(AudioDownloadTimeout))
            {

                audio = AudioHttp.GetByteArrayAsync(transcript.AudioUrl, cts.Token).GetAwaiter().GetResult();
            }

            if (audio == null || audio.Length == 0)
                return FetchAttempt.Retry("Fireflies audio download returned empty file");

            var fileName = $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.mp3";
            activity.AudioRecording.AddRevision(fileName, audio);
            db.SaveChanges();

            App.Log.Info($"FirefliesImport: imported {audio.Length} bytes for activity '{activity.Name}' from '{transcript.Title}'");
            return FetchAttempt.Ok($"Imported audio: {transcript.Title}");
        }
        catch (Exception ex)
        {

            var problem = $"{ex.GetType().Name}: {ex.Message}";
            App.Log.Warning($"FirefliesImport: audio attempt for '{firefliesId}' failed: {problem}");
            return FetchAttempt.Retry(problem);
        }
    }

    public static void MarkAudioImportFailed(AppDatabase db, Activity activity, string firefliesId, string problem)
    {
        var name = activity?.Name ?? "?";
        App.Log.Error($"Fireflies audio import failed for activity '{name}' (fireflies id '{firefliesId}'): {problem}");
        if (activity == null)
            return;

        try
        {

            var tracked = db.ActivitySet.SingleOrDefault(x => x == activity) ?? activity;
            tracked.ErrorMessage = Texts.In(tracked.Tenant ?? tracked.Deal?.Tenant, () => App.Translations.Calls.FirefliesDownloadFailed, problem);
            db.SaveChanges();
        }
        catch (Exception ex)
        {
            App.Log.Warning($"FirefliesImport: could not write the error onto '{name}': {ex.Message}");
        }
    }

    public static FetchAttempt ImportSummary(AppDatabase db, string firefliesId, Activity target, AppUser user,
    bool asEvidence = false)
    {
        if (target == null)
            return FetchAttempt.Fail(App.Translations.Integrations.ActivitySet);

        if (string.IsNullOrWhiteSpace(firefliesId))
            return FetchAttempt.Fail(App.Translations.Integrations.FirefliesIdSet);

        var variables = new { Id = firefliesId };

        var response = FirefliesUtils.ExecuteWithTokenFallback<FirefliesDto.SingleTranscript.DataResponse>(
                                    db,
                                    FirefliesQueries.GetSingleTranscript,
                                    variables,
                                    user,
        out _
                                );

        App.Log.Debug("Single transcript response", response);

        var transcript = response?.Transcript;
        if (transcript?.Id == null)
            return FetchAttempt.Fail(App.Translations.Integrations.FirefliesApiReturnedNullEmpty);

        if (transcript.Summary == null)
        {
            App.Log.Warning($"FirefliesImport: transcript '{firefliesId}' has no summary yet.");
            return FetchAttempt.Fail(App.Translations.Integrations.FirefliesHasSummaryMeetingYet);
        }

        var activity = db.ActivitySet.SingleOrDefault(x => x == target);
        if (activity == null)
            return FetchAttempt.Fail(App.Translations.Integrations.ActivityLongerExists);

        var text =
        $"{transcript.Summary.Notes}\n\n" +
        $"{transcript.Summary.Overview}\n\n" +
        $"Action items:\n{transcript.Summary.ActionItems}\n\n" +
        $"{transcript.Summary.ShorthandBullet}";

        if (asEvidence)
        {

            activity.AudioTranscript = HtmlUtils.EnsureHtml(text);
            db.SaveChangesWithoutEventPropagation();
            CallEvidenceRunner.AfterTranscript(db, activity);
            return FetchAttempt.Ok($"Imported as the call's evidence: {transcript.Title}");
        }

        activity.ActivitySummary = text;

        db.SaveChanges();

        return FetchAttempt.Ok($"Imported: {transcript.Title}");
    }

    public static string MoveRecording(AppDatabase db, Guid fromId, Guid toId, DateTime followUpsSince, bool apply)
    {
        var from = db.ActivitySet.FirstOrDefault(a => a.Id == fromId);
        var to = db.ActivitySet.FirstOrDefault(a => a.Id == toId);
        if (from == null || to == null)
            return $"Not done: activity {(from == null ? fromId : toId)} does not exist.";
        if (from.Deal == null || to.Deal == null || from.Deal.Id != to.Deal.Id)
            return $"Not done: '{from.Name}' and '{to.Name}' are not on the same deal.";
        if (!ActivityEvidence.HasAnyRecording(db, from))
            return $"Not done: '{from.Name}' has no recording (already moved?).";
        if (ActivityEvidence.HasAnyRecording(db, to))
            return $"Not done: '{to.Name}' already has a recording.";

        var followUps = db.ActivitySet
                                    .Where(a => a.PreviousActivity == from && a.ActivityState != ActivityState.CANCEL && a.DateCreated >= followUpsSince)
                                    .ToList();
        var toCancel = followUps.Where(a => AiOwnership.IsOpen(a.ActivityState)).ToList();
        var kept = followUps.Where(a => !AiOwnership.IsOpen(a.ActivityState)).ToList();
        var meetingId = from.MeetingId ?? "";
        var report = $"Recording of '{from.Name}' (Fireflies meeting '{meetingId}') -> '{to.Name}'; "
                                    + $"cancelled follow-ups of '{from.Name}': {(toCancel.Count == 0 ? "none" : string.Join(", ", toCancel.Select(a => $"'{a.Name}'")))}"
                                    + (kept.Count == 0 ? "." : $"; kept (already finished): {string.Join(", ", kept.Select(a => $"'{a.Name}' ({a.ActivityState?.Code})"))}.");
        if (!apply)
            return "DRY RUN - " + report;

        var revision = from.AudioRecording.GetLatestRevision();

        to.MeetingId = meetingId;
        to.AudioRecording.AddRevision(revision.FileName, revision.Content);
        db.SaveChanges();

        from.AudioRecording.DeleteAllRevisions();
        from.MeetingId = "";
        from.AudioTranscript = "";
        from.ErrorMessage = "";
        db.SaveChangesWithoutEventPropagation();

        foreach (var followUp in toCancel)
            followUp.ActivityState = ActivityState.CANCEL;
        db.SaveChanges();

        App.Log.Info($"FirefliesImport.MoveRecording: {report}");
        return report;
    }
}
