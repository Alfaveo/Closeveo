namespace Closeveo;

public static class OdorikCalls
{

    public const int InboundLookbackHours = 48;

    private const string InboundEvent = "SyncOdorikCalls.InboundCall";

    public const string MissedCallPrefix = "Missed call";

    public static bool IsMissedCall(Activity activity) =>
        activity?.Name != null
        && (activity.Name.StartsWith(MissedCallPrefix, StringComparison.Ordinal)
            || Texts.StartsWithAny(activity.Name, () => App.Translations.Calls.MissedCall));

    public static string IncomingCallName(AppDatabase db) => Texts.In(TenantConfig.AmbientTenant(db), () => App.Translations.Calls.IncomingCall);
    public static string OutgoingCallName(AppDatabase db) => Texts.In(TenantConfig.AmbientTenant(db), () => App.Translations.Calls.OutgoingCall);

    public static void Sync(AppDatabase db)
    {

        var settings = TenantConfig.AmbientOdorik();
        if (!settings.Enabled)
            return;
        var tenant = TenantMatch.TenantOf(db);
        if (tenant == null)
            return;
        var api = new OdorikApi();
        var activities = Scope.OfTenant(db, tenant, db.ActivitySet);

        List<OdorikDto.Call> calls;
        try
        {
            calls = api.RecentCalls();
        }
        catch (Exception ex)
        {
            App.Log.Warning($"Failed to fetch calls: {ex.Message}");
            return;
        }

        if (calls == null || calls.Count == 0)
        {
            App.Log.Info("No calls fetched");
            return;
        }

        App.Log.Info($"Fetched {calls.Count} calls");

        var byCallId = new Dictionary<string, Activity>();
        foreach (var known in activities.Where(x => x.VoipCallId != null && x.VoipCallId != ""))
            byCallId.TryAdd(known.VoipCallId, known);

        var knownSipIds = new HashSet<string>(
            activities.Where(x => x.SipInCallId != null && x.SipInCallId != "")
                          .Select(x => x.SipInCallId)
                          .AsEnumerable(),
            StringComparer.OrdinalIgnoreCase);

        int updated = 0;
        foreach (var c in calls)
        {
            if (c.ActiveCallId == null) continue;

            var acid = c.ActiveCallId.Value.ToString();

            if (!byCallId.TryGetValue(acid, out var activity)) continue;

            var sipIn = StripDomain(c.SipInCallId);
            var sipOut = StripDomain(c.SipOutCallId);
            var changed = false;

            if (!string.IsNullOrEmpty(sipIn) && string.IsNullOrEmpty(activity.SipInCallId))
            {
                activity.SipInCallId = sipIn;
                changed = true;
            }
            if (!string.IsNullOrEmpty(sipOut) && string.IsNullOrEmpty(activity.SipOutCallId))
            {
                activity.SipOutCallId = sipOut;
                changed = true;
            }

            if (!changed) continue;

            App.Log.Debug($"Activity {activity.Id}: acid={acid}, sipIn={activity.SipInCallId}, sipOut={activity.SipOutCallId}");
            updated++;
        }

        var since = DateTime.Now.AddHours(-InboundLookbackHours);
        int createdCount = 0, attachedCount = 0, unknownCount = 0, failedCount = 0;

        foreach (var c in calls)
        {
            if (c.Direction != "in") continue;

            var callTime = c.Date.Kind == DateTimeKind.Utc ? c.Date.ToLocalTime() : c.Date;
            if (callTime < since) continue;

            if (!VoipApi.IsOurLineNumber(db, c.DestinationNumber)) continue;
            if (VoipApi.IsOurNumber(db, c.SourceNumber)) continue;

            var acid = c.ActiveCallId?.ToString() ?? "";
            var sipId = StripDomain(c.SipInCallId) ?? "";

            if (acid == "" && sipId == "") continue;
            if (acid != "" && byCallId.ContainsKey(acid)) continue;
            if (sipId != "" && knownSipIds.Contains(sipId)) continue;

            var key = acid != "" ? acid : sipId;

            if (WebhookLog.ExceededAttempts(db, WebhookLog.SourceOdorik, key, InboundEvent, limit: 1)) continue;

            WebhookHistory history = null;
            try
            {
                history = WebhookLog.Start(db, WebhookLog.SourceOdorik, key, InboundEvent,
                    name: $"Odorik sync {key}",
                    payload: $"Date={callTime:yyyy-MM-dd HH:mm:ss}; From={c.SourceNumber}; To={c.DestinationNumber}; "
                           + $"Status={c.Status}; Length={c.Length}s; SipIn={sipId}; ActiveCallId={acid}",
                    participants: string.Join(", ", new[] { c.SourceNumber, c.DestinationNumber }
                        .Where(p => !string.IsNullOrWhiteSpace(p))));

                var lineOwner = VoipApi.OwnerOfLine(db, c.Line) ?? VoipApi.OwnerOfNumber(db, c.DestinationNumber);

                var placed = CallLinker.PlacePassiveCall(db, null, acid, c.SourceNumber, outbound: false,
                    IncomingCallName(db), "Odorik", lineOwner);
                if (placed.Rejected)
                {
                    WebhookLog.Finish(db, history, "Rejected by antispam");
                    continue;
                }
                var activity = placed.Activity;
                var isNew = placed.Created;

                if (activity == null)
                {
                    unknownCount++;
                    WebhookLog.Finish(db, history, WebhookLog.Error(
                        $"The call from {c.SourceNumber} on line {c.Line?.ToString() ?? "-"} has no owner"));
                    continue;
                }

                if (sipId != "" && string.IsNullOrWhiteSpace(activity.SipInCallId))
                    activity.SipInCallId = sipId;

                if (isNew && !c.Status.Equals("answered", StringComparison.OrdinalIgnoreCase))
                {
                    var missed = Texts.ReplacePrefix(activity.Name,
                        () => App.Translations.Calls.IncomingCall, () => App.Translations.Calls.MissedCall);
                    if (missed != null)
                        activity.Name = missed;
                }

                if (acid != "") byCallId.TryAdd(acid, activity);
                if (sipId != "") knownSipIds.Add(sipId);

                if (isNew) createdCount++; else attachedCount++;
                App.Log.Info($"Inbound call from {c.SourceNumber} ({c.Status}) -> activity '{activity.Name}' ({(isNew ? "created" : "existing")})");
                WebhookLog.Finish(db, history,
                    isNew ? $"Activity created ({c.Status})" : $"Attached to existing activity ({c.Status})", activity);
            }
            catch (Exception ex)
            {

                failedCount++;
                App.Log.Error($"OdorikCalls.Sync: inbound call {key} from {c.SourceNumber} failed", ex);
                WebhookLog.Finish(db, history, WebhookLog.Error(ex.Message));
            }
        }

        db.SaveChanges();

        var summary = $"Sync done: {updated} activities linked, {createdCount} created, {attachedCount} attached, "
                    + $"{unknownCount} unknown callers, {failedCount} failed";
        App.Log.Info(summary);

        var run = WebhookLog.Start(db, WebhookLog.SourceOdorik, $"{DateTime.Now:yyyyMMddHHmmss}", "SyncOdorikCalls.Run",
            name: "Odorik sync run", payload: $"Fetched {calls.Count} calls");
        WebhookLog.Finish(db, run, summary);
    }

    private static string StripDomain(string sipId)
    {
        if (string.IsNullOrEmpty(sipId)) return sipId;
        var at = sipId.IndexOf('@');
        return at > 0 ? sipId.Substring(0, at) : sipId;
    }
}
