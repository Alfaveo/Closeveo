namespace Closeveo;

using System;

public static class CallRecordDownload
{
    public static WebhookIntake.Result Fetch(AppDatabase db, Activity activity,
        Jetveo.Runtime.Api.Data.BusinessUser currentUser)
    {
        if (string.IsNullOrWhiteSpace(activity.VoipCallId))
            return WebhookIntake.Result.Failed("Missing call SID");

        if (ActivityEvidence.HasAnyRecording(db, activity))
            return WebhookIntake.Result.Done("The recording is already attached");

        var caller = db.AppUserSet.FirstOrDefault(u => u.Account == activity.UserCreated)
            ?? activity.AssignedTo
            ?? db.AppUserSet.FirstOrDefault(u => u.Account == currentUser);
        var provider = caller?.VoipProvider;

        if (provider == VoipProvider.Odorik)
            return FetchFromOdorik(db, activity);

        if (provider != null && provider != VoipProvider.Twilio)
            return WebhookIntake.Result.Failed($"Unsupported VoIP provider: {provider.Name}");

        if (caller == null)
            App.Log.Warning($"GetVoipCallRecord: no CRM user found for activity '{activity.Name}', assuming Twilio for call id {activity.VoipCallId}");

        return FetchFromTwilio(db, activity);
    }

    private static WebhookIntake.Result FetchFromOdorik(AppDatabase db, Activity activity)
    {
        try
        {
            var odorik = new OdorikApi();
            var call = odorik.FindCallByActiveCallId(activity.VoipCallId);

            if (call == null)
            {
                App.Log.Info($"GetVoipCallRecord: Odorik has no call with active_call_id {activity.VoipCallId} (activity '{activity.Name}')");
                return WebhookIntake.Result.Failed(
                    Texts.Format(App.Translations.Calls.OdorikNoCall, activity.VoipCallId));
            }

            var callInfo = $"{call.Date.ToLocalTime():dd.MM.yyyy HH:mm}, {call.SourceNumber} -> {call.DestinationNumber}, "
                         + $"{call.Status}, {call.Length}s, line {call.Line?.ToString() ?? "-"}";
            App.Log.Info($"GetVoipCallRecord: Odorik call found ({callInfo}) but it carries no recording (recording={call.Recording?.ToString() ?? "null"})");
            return WebhookIntake.Result.Failed(
                Texts.Format(App.Translations.Calls.OdorikNoRecording, callInfo));
        }
        catch (Exception ex)
        {
            App.Log.Error($"GetVoipCallRecord: Odorik lookup failed for activity '{activity.Name}' (call id {activity.VoipCallId})", ex);
            return WebhookIntake.Result.Failed(Texts.Format(App.Translations.Calls.OdorikLookupFailed, ex.Message));
        }
    }

    private static WebhookIntake.Result FetchFromTwilio(AppDatabase db, Activity activity)
    {
        try
        {
            var recording = new TwilioApi().GetRecording(activity.VoipCallId);
            Attach(db, activity, recording.Data);
            return WebhookIntake.Result.Done("");
        }
        catch (TwilioApi.RecordingNotReadyException ex)
        {

            App.Log.Info($"GetVoipCallRecord: Twilio has no recording yet for activity '{activity.Name}' - {ex.Message}");
            return WebhookIntake.Result.Failed(App.Translations.Calls.RecordingNotYet);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("404"))
        {
            return WebhookIntake.Result.Failed(App.Translations.Calls.RecordNotFound);
        }
        catch (Exception ex)
        {
            App.Log.Error($"GetVoipCallRecord failed for activity '{activity.Name}' (CallSid {activity.VoipCallId})", ex);
            activity.ErrorMessage = Texts.In(activity.Tenant ?? activity.Deal?.Tenant, () => App.Translations.Calls.RecordingDownloadFailed, ex.Message);
            db.SaveChanges();
            return WebhookIntake.Result.Failed(Texts.Format(App.Translations.Calls.RecordingDownloadFailed, ex.Message));
        }
    }

    private static void Attach(AppDatabase db, Activity activity, byte[] bytes)
    {
        activity.AudioRecording.AddRevision($"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.mp3", bytes);
        activity.ErrorMessage = "";
        db.SaveChanges();
    }
}
