namespace Closeveo;

using System;
using System.Collections.Generic;

public static class OdorikRecordings
{
    private const string EventRecording = "OdorikWebhook.EventRecording";

    private const int CallListAttempts = 2;

    public static void Handle(AppDatabase db, OdorikDto.FileWebhook payload)
    {

        WebhookHistory history = null;

        try
        {
            if (payload == null)
            {
                App.Log.Warning("OdorikWebhook: payload is not FileWebhook");
                return;
            }

            App.Log.Info($"OdorikWebhook: CallId: {payload.CallId}, From: {payload.From}, To: {payload.To}, Duration: {payload.Duration}, Time: {payload.Time}, Bytes: {payload.FileBytes?.Length ?? 0}");

            var sipId = StripDomain(payload.CallId);

            if (string.IsNullOrEmpty(sipId))
            {
                App.Log.Warning("OdorikWebhook: payload has no CallId");
                return;
            }

            if (WebhookLog.AlreadyHandled(db, WebhookLog.SourceOdorik, sipId, EventRecording))
            {
                App.Log.Warning($"OdorikWebhook [{EventRecording}]: sip {sipId} has already been processed, skipping the duplicate");
                return;
            }

            if (WebhookLog.ExceededAttempts(db, WebhookLog.SourceOdorik, sipId, EventRecording))
            {
                App.Log.Warning($"OdorikWebhook [{EventRecording}]: sip {sipId} exceeded the attempt limit");
                return;
            }

            history = WebhookLog.Start(db, WebhookLog.SourceOdorik, sipId,
                eventType: EventRecording,
                name: $"Odorik {sipId}",
                payload: $"CallId={payload.CallId ?? "-"}; "
                       + $"From={payload.From ?? "-"}; "
                       + $"To={payload.To ?? "-"}; "
                       + $"Duration={payload.Duration}; "
                       + $"Time={payload.Time}; "
                       + $"FileName={payload.FileName ?? "-"}; "
                       + $"Bytes={payload.FileBytes?.Length ?? 0}",
                participants: string.Join(", ", new[] { payload.From, payload.To }
                    .Where(p => !string.IsNullOrWhiteSpace(p))));

            if (payload.FileBytes == null || payload.FileBytes.Length == 0)
            {
                App.Log.Warning($"OdorikWebhook: sip={sipId} has no file bytes");
                WebhookLog.Finish(db, history, WebhookLog.Error("The webhook contains no file"));
                return;
            }

            var legs = MatchCallLegs(db, sipId);

            if (legs.ActiveCallIds.Count == 0)
            {

                App.Log.Warning($"OdorikWebhook: sip={sipId} not found in Odorik call list "
                    + $"({legs.ListedCalls} call(s) listed, newest {legs.NewestListed ?? "-"})");

                legs.InboundCaller = VoipApi.IsOurNumber(db, payload.To) && !VoipApi.IsOurNumber(db, payload.From) ? payload.From : null;
                legs.OutboundCustomer = VoipApi.IsOurNumber(db, payload.From) && !VoipApi.IsOurNumber(db, payload.To)
                    ? payload.To
                    : null;
            }

            var lineOwner = VoipApi.OwnerOfLine(db, legs.LineId)
                ?? VoipApi.OwnerOfNumber(db, payload.From)
                ?? VoipApi.OwnerOfNumber(db, payload.To);

            var match = ResolveActivity(db, payload, legs, lineOwner);

            if (match.Rejected)
            {
                App.Log.Info($"OdorikWebhook: sip={sipId} rejected by antispam, nothing stored");
                WebhookLog.Finish(db, history, "Rejected by antispam");
                return;
            }

            if (match.Activity == null)
            {
                var reason = legs.ActiveCallIds.Count == 0
                    ? $"Call sip={sipId} not found in the Odorik API and no owner for an activity"
                    : $"No activity with VoipCallId={string.Join("/", legs.ActiveCallIds)}"
                      + (legs.OutboundCustomer != null ? $" and no recent call to {legs.OutboundCustomer}" : "")
                      + " and no owner for an activity";

                App.Log.Warning($"OdorikWebhook: {reason} (sip={sipId}, caller={legs.InboundCaller ?? "-"}, customer={legs.OutboundCustomer ?? "-"}), recording LOST");
                WebhookLog.Finish(db, history, WebhookLog.Error(reason));
                return;
            }

            var activity = match.Activity;

            if (string.IsNullOrWhiteSpace(activity.VoipCallId) && !string.IsNullOrWhiteSpace(match.ActiveCallId))
                activity.VoipCallId = match.ActiveCallId;

            var party = legs.OutboundCustomer ?? legs.InboundCaller ?? activity.Contact?.Phone;
            if (!string.IsNullOrWhiteSpace(party))
                history.Participants = party;

            WebhookLog.Finish(db, history, WebhookLog.StateReceived, activity);

            db.SaveChanges();

            if (ActivityEvidence.HasAnyRecording(db, activity))
            {
                var redirected = PlaceSecondRecording(db, history, payload, legs, match, party, lineOwner);
                if (redirected == null)
                    return;
                activity = redirected;
            }

            activity.SipInCallId = sipId;

            activity.AudioRecording.AddRevision(FileNameFor(payload, party), payload.FileBytes);
            activity.ErrorMessage = "";
            db.SaveChanges();

            App.Log.Info($"OdorikWebhook: recording attached to activity {activity.Id} (activeCallId={match.ActiveCallId}, sip={sipId}, size={payload.FileBytes.Length})");
            WebhookLog.Finish(db, history, $"Recording attached ({payload.FileBytes.Length} B)", activity);
        }
        catch (Exception ex)
        {
            App.Log.Error("OdorikWebhook failed", ex);

            WebhookLog.Finish(db, history, WebhookLog.Error(ex.Message));
        }
    }

    private sealed class CallLegs
    {
        public List<string> ActiveCallIds = new List<string>();
        public string InboundCaller;
        public string InboundCallId;

        public long? LineId;

        public string OutboundCustomer;

        public int ListedCalls;
        public string NewestListed;
    }

    private sealed class ActivityMatch
    {
        public Activity Activity;
        public string ActiveCallId;

        public bool MatchedByOwnCallId;
        public bool Rejected;
    }

    private static CallLegs MatchCallLegs(AppDatabase db, string sipId)
    {
        var legs = new CallLegs();

        for (int attempt = 0; attempt < CallListAttempts && legs.ActiveCallIds.Count == 0; attempt++)
        {
            if (attempt > 0) System.Threading.Thread.Sleep(2000);

            try
            {
                var calls = new OdorikApi().RecentCalls() ?? new List<OdorikDto.Call>();
                legs.ListedCalls = calls.Count;
                legs.NewestListed = OdorikApi.NewestDate(calls);

                var matched = calls
                    .Where(c => StripDomain(c.SipInCallId) == sipId || StripDomain(c.SipOutCallId) == sipId)
                    .ToList();

                if (matched.Count == 0) continue;

                var roots = matched.Select(RedirectionRoot).Distinct().ToList();
                var group = calls.Where(c => roots.Contains(RedirectionRoot(c))).ToList();

                legs.ActiveCallIds = group
                    .Where(c => c.ActiveCallId != null)
                    .Select(c => c.ActiveCallId.Value.ToString())
                    .Distinct()
                    .ToList();

                var inLeg = group.FirstOrDefault(c => c.Direction == "in"
                    && VoipApi.IsOurLineNumber(db, c.DestinationNumber)
                    && !VoipApi.IsOurNumber(db, c.SourceNumber));
                legs.InboundCaller = inLeg?.SourceNumber;
                legs.InboundCallId = inLeg?.ActiveCallId?.ToString();

                var outLeg = group.FirstOrDefault(c => c.Direction != "in"
                    && !string.IsNullOrWhiteSpace(c.DestinationNumber)
                    && !VoipApi.IsOurNumber(db, c.DestinationNumber));

                var lines = group.Where(c => c.Line != null).Select(c => c.Line).Distinct().ToList();
                legs.LineId = lines.FirstOrDefault();

                var siblings = new List<OdorikDto.Call>();
                if (inLeg == null && outLeg == null)
                {
                    var start = group.Min(c => c.Date);
                    var end = group.Max(c => c.Date);
                    siblings = calls
                        .Where(c => !roots.Contains(RedirectionRoot(c))
                            && (lines.Count == 0 || lines.Contains(c.Line))
                            && c.Date >= start.AddSeconds(-15) && c.Date <= end.AddMinutes(2)
                            && !(c.Direction == "in" && !VoipApi.IsOurNumber(db, c.SourceNumber)))
                        .OrderBy(c => Math.Abs((c.Date - start).TotalSeconds))
                        .ToList();

                    foreach (var id in siblings.Where(c => c.ActiveCallId != null).Select(c => c.ActiveCallId.Value.ToString()))
                        if (!legs.ActiveCallIds.Contains(id)) legs.ActiveCallIds.Add(id);

                    outLeg = siblings.FirstOrDefault(c => c.Direction != "in"
                        && !string.IsNullOrWhiteSpace(c.DestinationNumber)
                        && !VoipApi.IsOurNumber(db, c.DestinationNumber));
                }
                legs.OutboundCustomer = outLeg?.DestinationNumber;

                App.Log.Info($"OdorikWebhook: sip={sipId} legs: {string.Join(" | ", group.Select(Describe))}");

                if (siblings.Count > 0)
                    App.Log.Warning($"OdorikWebhook: sip={sipId} — matched BY TIME on line "
                        + $"{legs.LineId?.ToString() ?? "-"} (no outside caller and no customer leg in the group, "
                        + $"so this is a callback placed from the line). Candidates within −15 s/+2 min: "
                        + $"{string.Join(" | ", siblings.Select(Describe))}"
                        + $"; customer taken as '{outLeg?.DestinationNumber ?? "-"}'.");
            }
            catch (Exception ex)
            {
                App.Log.Warning($"OdorikWebhook: reading the Odorik call list failed (attempt {attempt + 1}): {ex.Message}");
            }
        }

        return legs;
    }

    private static ActivityMatch ResolveActivity(AppDatabase db, OdorikDto.FileWebhook payload,
        CallLegs legs, AppUser lineOwner)
    {
        var match = new ActivityMatch();

        var activities = TenantMatch.Activities(db);

        foreach (var id in legs.ActiveCallIds)
        {
            var found = activities.FirstOrDefault(a => a.VoipCallId == id);
            if (found != null)
            {
                match.Activity = found;
                match.ActiveCallId = id;
                match.MatchedByOwnCallId = true;
                return match;
            }
        }

        var (number, isOutbound) = CallLinker.ResolveCallParty(
            legs.InboundCaller, legs.OutboundCustomer, payload.From, payload.To,
            VoipApi.IsOurNumber(db, payload.From), VoipApi.IsOurNumber(db, payload.To));
        match.ActiveCallId = (!isOutbound ? legs.InboundCallId : null) ?? legs.ActiveCallIds.FirstOrDefault() ?? "";
        var prefix = isOutbound ? OdorikCalls.OutgoingCallName(db) : OdorikCalls.IncomingCallName(db);
        var placed = CallLinker.PlacePassiveCall(db, null, match.ActiveCallId, number, isOutbound, prefix, "Odorik", lineOwner);
        match.Activity = placed.Activity;
        match.Rejected = placed.Rejected;
        return match;
    }

    private static Activity PlaceSecondRecording(AppDatabase db, WebhookHistory history,
        OdorikDto.FileWebhook payload, CallLegs legs, ActivityMatch match, string party, AppUser lineOwner)
    {
        var taken = match.Activity;
        var existing = LatestRecordingOf(db, taken);

        var existingFingerprint = ContentFingerprint(existing);
        if (existingFingerprint != null && existingFingerprint == ContentFingerprint(payload.FileBytes))
        {
            App.Log.Info($"OdorikWebhook: activity '{taken.Name}' already holds this very file ({existing.Length} B), ignoring the duplicate");
            WebhookLog.Finish(db, history, WebhookLog.StateDuplicate, taken);
            return null;
        }

        if (match.MatchedByOwnCallId)
        {

            App.Log.Info($"OdorikWebhook: activity '{taken.Name}' placed this call itself (VoipCallId "
                + $"{match.ActiveCallId}) — adding this file ({payload.Duration}s, {payload.FileBytes.Length} B) "
                + "as a further revision of the same call, not as another one");
            return taken;
        }

        if (ActivityEvidence.AwaitsNewRecording(db, taken))
        {

            App.Log.Info($"OdorikWebhook: activity '{taken.Name}' awaits a new recording after No response — "
                + $"adding this file ({payload.Duration}s, {payload.FileBytes.Length} B) as a further revision");
            return taken;
        }

        var (number, isOutbound) = CallLinker.ResolveCallParty(
            legs.InboundCaller, legs.OutboundCustomer, payload.From, payload.To,
            VoipApi.IsOurNumber(db, payload.From), VoipApi.IsOurNumber(db, payload.To));
        var prefix = isOutbound ? OdorikCalls.OutgoingCallName(db) : OdorikCalls.IncomingCallName(db);
        var placed = CallLinker.PlacePassiveCall(db, null, match.ActiveCallId ?? "",
            number ?? party ?? taken.Contact?.Phone, isOutbound, prefix, "Odorik",
            lineOwner ?? taken.AssignedTo, allowExisting: false, excludeActivityId: taken.Id);
        if (placed.Rejected)
        {
            WebhookLog.Finish(db, history, "Rejected by antispam");
            return null;
        }
        var second = placed.Activity;

        if (second != null && second.Id != taken.Id)
        {
            App.Log.Warning($"OdorikWebhook: activity '{taken.Name}' already holds a recording ({existing?.Length ?? 0} B); "
                + $"this is another call ({payload.Duration}s, {payload.FileBytes.Length} B) — attached to activity '{second.Name}' instead");
            WebhookLog.Finish(db, history, WebhookLog.StateReceived, second);
            db.SaveChanges();
            return second;
        }

        App.Log.Warning($"OdorikWebhook: activity '{taken.Name}' already holds a recording and no second activity could be created — adding this recording as a further revision");
        return taken;
    }

    private static string FileNameFor(OdorikDto.FileWebhook payload, string party)
    {
        if (string.IsNullOrWhiteSpace(party))
            return payload.FileName;

        var extension = System.IO.Path.GetExtension(payload.FileName ?? "");
        return $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_{(PhoneUtils.Normalize(party) is string digits ? "+" + digits : party.Trim())}"
             + (string.IsNullOrEmpty(extension) ? ".mp3" : extension);
    }

    private static string StripDomain(string sipId)
    {
        if (string.IsNullOrEmpty(sipId)) return sipId;
        var at = sipId.IndexOf('@');
        return at > 0 ? sipId.Substring(0, at) : sipId;
    }

    private static string RedirectionRoot(OdorikDto.Call call)
        => string.IsNullOrWhiteSpace(call.RedirectionParentId) ? call.Id.ToString() : call.RedirectionParentId;

    private static byte[] LatestRecordingOf(AppDatabase db, Activity call)
    {
        var holder = call.AudioRecording;
        return holder?.HasAnyRevision() == true ? holder.GetLatestRevision()?.Content : null;
    }

    private static string ContentFingerprint(byte[] content)
        => content == null || content.Length == 0
            ? null
            : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content), 0, 16);

    private static string Describe(OdorikDto.Call c)
        => $"{c.Date:yyyy-MM-dd HH:mm:ss} {c.Direction} {c.SourceNumber}->{c.DestinationNumber}"
         + $" line={c.Line?.ToString() ?? "-"} acid={c.ActiveCallId?.ToString() ?? "-"}"
         + $" parent={c.RedirectionParentId ?? "-"} {c.Status} {c.Length}s";
}
