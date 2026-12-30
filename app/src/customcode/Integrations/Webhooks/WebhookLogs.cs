namespace Closeveo;

using System;
using System.Linq;

public static class WebhookLog
{
    public const string SourceTwilio = "Twilio";
    public const string SourceOdorik = "Odorik";
    public const string SourceFireflies = "Fireflies";
    public const string SourceMicrosoftCalendar = "MicrosoftCalendar";
    public const string SourceKonverzky = "Konverzky";
    public const string SourceCalCom = "CalCom";

    public const string SourceFlowErp = "FlowERP";

    public const string StateReceived = "Received";
    public const string StateDuplicate = "Duplicate";

    public const int AttemptLimit = 5;

    public static readonly TimeSpan DefaultInFlightWindow = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan VoipInFlightWindow = TimeSpan.FromMinutes(10);

    public static TimeSpan InFlightWindowFor(string source)
        => source == SourceOdorik || source == SourceTwilio ? VoipInFlightWindow : DefaultInFlightWindow;

    public enum Delivery
    {

        Fresh,

        Handled,

        InFlight,
    }

    public static Delivery Classify(AppDatabase db, string source, string externalId, string eventType,
        TimeSpan? inFlightWindow = null)
    {
        if (db == null || string.IsNullOrWhiteSpace(externalId))
            return Delivery.Fresh;

        var evt = eventType ?? "";
        var history = Scope.OfTenant(db, TenantMatch.TenantOf(db), db.WebhookHistorySet);

        var handled = history.Any(w => w.Source == source
            && w.ExternalId == externalId
            && w.EventType == evt
            && (w.State == null || (!w.State.StartsWith("Error") && w.State != StateReceived && w.State != StateDuplicate)));

        if (handled)
            return Delivery.Handled;

        var inFlightSince = DateTime.Now.Subtract(inFlightWindow ?? InFlightWindowFor(source));

        var inFlight = history.Any(w => w.Source == source
            && w.ExternalId == externalId
            && w.EventType == evt
            && w.State == StateReceived
            && w.ReceivedAt > inFlightSince);

        return inFlight ? Delivery.InFlight : Delivery.Fresh;
    }

    public static bool AlreadyHandled(AppDatabase db, string source, string externalId, string eventType,
        TimeSpan? inFlightWindow = null)
        => Classify(db, source, externalId, eventType, inFlightWindow) != Delivery.Fresh;

    public static bool ExceededAttempts(AppDatabase db, string source, string externalId, string eventType,
        int limit = AttemptLimit)
    {
        if (db == null || string.IsNullOrWhiteSpace(externalId))
            return false;

        var evt = eventType ?? "";
        var history = Scope.OfTenant(db, TenantMatch.TenantOf(db), db.WebhookHistorySet);
        return history.Count(w => w.Source == source && w.ExternalId == externalId && w.EventType == evt) >= limit;
    }

    public static WebhookHistory Start(AppDatabase db, string source, string externalId,
        string eventType, string name = null, string payload = null, string reference = null,
        string participants = null)
    {
        var row = db.WebhookHistorySet.Add(new WebhookHistory
        {
            Source = source ?? "",
            ExternalId = externalId ?? "",
            EventType = eventType ?? "",
            Name = name ?? "",
            Payload = payload ?? "",
            ClientReferenceId = reference ?? "",
            Participants = participants ?? "",
            ReceivedAt = DateTime.Now,
            State = StateReceived,

            Tenant = TenantMatch.TenantOf(db),
        });

        db.SaveChanges();
        return row;
    }

    public static void Finish(AppDatabase db, WebhookHistory row, string state, Activity activity = null)
    {
        if (db == null || row == null)
            return;

        try
        {
            row.State = state ?? "";
            if (activity != null)
            {
                row.ParsedActivity = activity;
                if (string.IsNullOrWhiteSpace(row.Name))
                    row.Name = activity.Name ?? "";
            }
            db.SaveChanges();
        }
        catch (Exception ex)
        {
            App.Log.Warning($"WebhookLog: failed to write state '{state}' to WebhookHistory: {ex.Message}");
        }
    }

    public static string Error(string message) => $"Error: {message}";

    public static string Fingerprint(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return "";

        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(payload));

        return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }
}
