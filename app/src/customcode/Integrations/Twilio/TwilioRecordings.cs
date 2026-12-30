namespace Closeveo;

using System;
using System.Collections.Generic;

public static class TwilioRecordings
{
    public static WebhookIntake.Result Handle(AppDatabase db, TwilioWebhook.Payload payload)
    {

        WebhookHistory history = null;

        try
        {
            if (payload == null)
                return WebhookIntake.Result.Failed("Missing Twilio webhook payload");

            App.Log.Info($"Twilio recording webhook: source={payload.Source ?? "-"}, callSid={payload.CallSid ?? "-"}, activity={payload.ActivityId?.ToString() ?? "-"}, from={payload.From ?? "-"}");

            if (string.IsNullOrWhiteSpace(payload.CallSid) && payload.ActivityId == null)
                return WebhookIntake.Result.Failed("Neither jvCallSid nor jvActivity was provided");

            var externalId = !string.IsNullOrWhiteSpace(payload.CallSid)
                ? payload.CallSid
                : payload.ActivityId?.ToString();

            var eventType = TwilioWebhook.EventRecording;

            var delivery = WebhookLog.Classify(db, WebhookLog.SourceTwilio, externalId, eventType);

            if (delivery == WebhookLog.Delivery.Handled)
            {
                App.Log.Warning($"Twilio webhook [{eventType}]: CallSid {externalId} has already been processed, skipping the duplicate");
                return WebhookIntake.Result.Done("Duplicate webhook");
            }

            if (delivery == WebhookLog.Delivery.InFlight)
            {

                App.Log.Warning($"Twilio webhook [{eventType}]: CallSid {externalId} is still being processed by another attempt, asking Twilio to deliver it again");
                return WebhookIntake.Result.Failed("Webhook for this CallSid is still in flight");
            }

            if (WebhookLog.ExceededAttempts(db, WebhookLog.SourceTwilio, externalId, eventType))
            {
                App.Log.Warning($"Twilio webhook [{eventType}]: CallSid {externalId} exceeded the attempt limit");
                return WebhookIntake.Result.Failed("CallSid exceeded limit");
            }

            history = WebhookLog.Start(db, WebhookLog.SourceTwilio, externalId,
                eventType: eventType,

                name: $"Twilio {externalId}",
                payload: $"{TwilioWebhook.CallSidParam}={payload.CallSid ?? "-"}; "
                       + $"{TwilioWebhook.ActivityParam}={payload.ActivityId?.ToString() ?? "-"}; "
                       + $"{TwilioWebhook.FromParam}={payload.From ?? "-"}; "
                       + $"{TwilioWebhook.SourceParam}={payload.Source ?? "-"}",
                reference: payload.Source,
                participants: payload.From);

            var placed = CallLinker.PlacePassiveCall(db, payload.ActivityId, payload.CallSid, payload.From,
                outbound: false, OdorikCalls.IncomingCallName(db), WebhookLog.SourceTwilio,
                fallbackOwner: null, lastResortOwner: () => UserUtils.ResolveDealOwner(db));
            if (placed.Rejected)
            {
                WebhookLog.Finish(db, history, "Rejected by antispam");
                return WebhookIntake.Result.Done("Rejected by antispam");
            }
            var activity = placed.Activity;

            if (activity == null)
            {

                WebhookLog.Finish(db, history, WebhookLog.Error("Could not resolve an activity and no owner exists to create one for"));
                return WebhookIntake.Result.Failed("Could not resolve an activity for this call");
            }

            if (string.IsNullOrWhiteSpace(activity.VoipCallId) && !string.IsNullOrWhiteSpace(payload.CallSid))
                activity.VoipCallId = payload.CallSid;

            WebhookLog.Finish(db, history, WebhookLog.StateReceived, activity);
            db.SaveChanges();

            if (ActivityEvidence.HasAnyRecording(db, activity))
            {
                App.Log.Info($"Twilio recording webhook: activity '{activity.Name}' already has a recording, ignoring duplicate callback");
                WebhookLog.Finish(db, history, WebhookLog.StateDuplicate, activity);
                return WebhookIntake.Result.Done("Duplicate");
            }

            var callSid = !string.IsNullOrWhiteSpace(activity.VoipCallId) ? activity.VoipCallId : payload.CallSid;

            EngineQueue.ScheduleCommand(db, EngineQueue.CmdTwilioRecording,
                EngineQueue.TwilioPayload(callSid, activity), DateTime.Now, activity);

            WebhookLog.Finish(db, history, "Recording download queued", activity);
            return WebhookIntake.Result.Done("Recording download queued");
        }
        catch (Exception ex)
        {
            App.Log.Error("Twilio recording webhook failed", ex);
            WebhookLog.Finish(db, history, WebhookLog.Error(ex.Message));
            return WebhookIntake.Result.Failed($"Error: {ex.Message}");
        }
    }

    internal static FetchAttempt Fetch(AppDatabase db, Activity activity, string callSid)
    {
        if (activity == null)
            return FetchAttempt.Fail(App.Translations.Integrations.ActivityFound);

        if (string.IsNullOrWhiteSpace(callSid))
            return FetchAttempt.Fail(App.Translations.Integrations.ActivityCarriesCallsid);

        if (ActivityEvidence.HasAnyRecording(db, activity))
            return FetchAttempt.Ok("Activity already has a recording");

        try
        {
            var recording = new TwilioApi().GetRecording(callSid);

            if (recording == null || recording.Data.Length == 0)
                return FetchAttempt.Retry("Twilio returned an empty recording");

            activity.AudioRecording.AddRevision($"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.mp3", recording.Data);
            activity.ErrorMessage = "";
            db.SaveChanges();

            App.Log.Info($"Twilio recording: attached {recording.Data.Length} bytes (recording {recording.RecordSid}) to activity '{activity.Name}'");
            return FetchAttempt.Ok($"Recording attached ({recording.Data.Length} B)");
        }
        catch (TwilioApi.RecordingNotReadyException ex)
        {
            return FetchAttempt.Retry(ex.Message);
        }
        catch (Exception ex)
        {

            App.Log.Error($"Twilio recording: failed to attach the recording for CallSid {callSid}", ex);
            activity.ErrorMessage = Texts.In(activity.Tenant ?? activity.Deal?.Tenant, () => App.Translations.Calls.RecordingDownloadFailed, ex.Message);
            db.SaveChanges();
            return FetchAttempt.Fail(ex.Message);
        }
    }

    internal static void GiveUp(AppDatabase db, Activity activity, string problem)
    {
        if (activity == null)
            return;

        App.Log.Warning($"Twilio recording: still not available for CallSid '{activity.VoipCallId ?? "-"}' — {problem}");
        activity.ErrorMessage = Texts.In(activity.Tenant ?? activity.Deal?.Tenant, () => App.Translations.Calls.RecordingLater);
        db.SaveChanges();
    }
}
