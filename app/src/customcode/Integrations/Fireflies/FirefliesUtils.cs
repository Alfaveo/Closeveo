namespace Closeveo;

using System;
using System.Text.Json;

public class FirefliesUtils
{
    public FirefliesUtils()
    {
    }

    private static readonly TimeSpan TokenCheckFor = TimeSpan.FromMinutes(10);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime At, bool Valid)> TokenChecks
                = new System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime, bool)>();

    public static bool CheckToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return false;

        var key = token.Trim();
        if (TokenChecks.TryGetValue(key, out var cached) && DateTime.Now - cached.At < TokenCheckFor)
            return cached.Valid;

        var api = new FirefliesApi();
        bool valid;
        try
        {
            var user = api.Execute<FirefliesDto.UserInfo.UserResponse>(key, FirefliesQueries.GetUser);
            App.Log.Debug($"User: {user.User.Name} ({user.User.Email}) ({user.User.UserId})");
            valid = user.User.UserId != null;
        }
        catch (Exception ex)
        {
            App.Log.Debug($"CheckToken: Fireflies rejected the token — {ex.Message}");
            valid = false;
        }

        if (TokenChecks.Count >= 1000)
            TokenChecks.Clear();
        TokenChecks[key] = (DateTime.Now, valid);
        return valid;
    }

    public static void ForgetTokenCheck(string token)
    {
        if (!string.IsNullOrWhiteSpace(token))
            TokenChecks.TryRemove(token.Trim(), out _);
    }

    internal static string NoConversationReason(bool? silentMeeting, System.Collections.Generic.ICollection<FirefliesDto.SpeakerDto> speakers)
    {
        if (silentMeeting == true)
            return "Fireflies marked it as a silent meeting";
        if (speakers != null && speakers.Count == 0)
            return "Fireflies detected no speaker";
        return null;
    }

    internal static string NoConversationEvidence(string reason) =>
    $"<p>[00:00] [No conversation: nobody spoke in this online meeting ({reason}). The recording was not transcribed.]</p>";

    internal static bool RecordNoConversation(AppDatabase db, Activity activity, string reason)
    {
        if (activity == null || ActivityEvidence.HasCallEvidence(db, activity))
            return false;
        activity.AudioTranscript = NoConversationEvidence(reason);
        db.SaveChangesWithoutEventPropagation();
        CallEvidenceRunner.AfterTranscript(db, activity);
        return true;
    }

    public static bool LooksLikeFirefliesId(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        var s = id.Trim();
        if (s.Length != 26)
            return false;

        const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        for (int i = 0; i < s.Length; i++)
        {
            if (alphabet.IndexOf(char.ToUpperInvariant(s[i])) < 0)
                return false;
        }

        return s[0] >= '0' && s[0] <= '7';
    }

    public static string[] CandidateTokens(AppDatabase db, AppUser preferred = null)
    {
        var list = new System.Collections.Generic.List<string>();

        void Add(string t)
        {
            if (string.IsNullOrWhiteSpace(t))
                return;
            var v = t.Trim();
            if (!list.Contains(v))
                list.Add(v);
        }

        Add(preferred?.FirefliesToken);

        if (db != null)
        {
            try
            {

                var users = TenantMatch.Users(db)
                                                    .Where(u => u.FirefliesToken != null && u.FirefliesToken != "")

                                                    .OrderByDescending(u => u.FirefliesEnabled)
                                                    .ToArray();

                foreach (var u in users)
                    Add(u.FirefliesToken);
            }
            catch (Exception ex)
            {
                App.Log.Warning($"CandidateTokens: failed to load user Fireflies tokens — {ex.Message}");
            }
        }

        return list.ToArray();
    }

    public static TResponse ExecuteWithTokenFallback<TResponse>(
                AppDatabase db, string query, object variables, AppUser preferred, out string usedToken)
    {
        usedToken = null;

        var tokens = CandidateTokens(db, preferred);
        if (tokens.Length == 0)
            throw new UnauthorizedAccessException("Fireflies: no token is configured — neither team nor user.");

        var api = new FirefliesApi();
        UnauthorizedAccessException lastAuthError = null;

        for (int i = 0; i < tokens.Length; i++)
        {
            try
            {
                var result = api.Execute<TResponse>(tokens[i], query, variables);
                usedToken = tokens[i];

                if (i > 0)
                    App.Log.Warning($"Fireflies: only token {i + 1} of {tokens.Length} succeeded — it belongs to {OwnerOfToken(db, tokens[i])}, "
                        + $"and the server rejected the ones before it (auth_failed). Fix the expired token, otherwise the whole "
                        + $"integration runs on a fallback and will fail completely when that one expires.");

                return result;
            }
            catch (UnauthorizedAccessException ex)
            {
                lastAuthError = ex;
                App.Log.Warning($"Fireflies: token {i + 1} of {tokens.Length} ({OwnerOfToken(db, tokens[i])}) rejected (auth_failed)"
                    + (i + 1 < tokens.Length ? ", trying the next one." : " — there is no other one left."));
            }
        }

        throw lastAuthError;
    }

    private static string OwnerOfToken(AppDatabase db, string token)
    {
        if (db == null || string.IsNullOrWhiteSpace(token))
            return "an unknown user";
        try
        {
            var owner = db.AppUserSet.FirstOrDefault(u => u.FirefliesToken == token);
            return owner == null ? "an unknown user" : (owner.Email ?? owner.Name ?? "an unnamed user");
        }
        catch (Exception)
        {
            return "an unknown user";
        }
    }

    public static FirefliesDto.Webhook DeserializeWebhook(string payloadJson)
    {
        if (string.IsNullOrEmpty(payloadJson))
            return null;

        try
        {
            return JsonSerializer.Deserialize<FirefliesDto.Webhook>(payloadJson);
        }
        catch (Exception ex)
        {
            App.Log.Error($"Failed to deserialize Fireflies webhook: {ex.Message}");
            return null;
        }
    }

    public static string FindMeetingIdForActivity(AppDatabase db, Activity activity, int windowDays = 14)
    {
        try
        {
            if (activity == null)
                return null;

            var contactEmails = DealContacts.EmailsOf(activity);

            if (contactEmails.Length == 0)
            {
                App.Log.Info($"FindMeetingIdForActivity: activity '{activity.Name}' has no contact e-mail, cannot identify a Fireflies meeting for it.");
                return null;
            }

            if (CandidateTokens(db, activity.AssignedTo).Length == 0)
            {
                App.Log.Info("FindMeetingIdForActivity: no Fireflies token available, skipping the lookup.");
                return null;
            }

            var centre = activity.PlannedTo ?? DateTime.Now;
            if (centre > DateTime.Now.AddDays(windowDays))
            {
                App.Log.Info($"FindMeetingIdForActivity: '{activity.Name}' is planned for {centre:yyyy-MM-dd} — the recording cannot exist yet, not searching.");
                return null;
            }
            var variables = new
            {
                from = centre.AddDays(-windowDays).ToUniversalTime().ToString("O"),
                to = centre.AddDays(windowDays).ToUniversalTime().ToString("O"),
                limit = 50
            };

            var response = ExecuteWithTokenFallback<FirefliesDto.Transcripts.DataResponse>(
                                        db, FirefliesQueries.GetTranscripts, variables, activity.AssignedTo, out _);

            var transcripts = response?.Transcripts;
            if (transcripts == null || transcripts.Count == 0)
            {
                App.Log.Info($"FindMeetingIdForActivity: Fireflies returned no transcripts in the {windowDays}-day window around {centre:yyyy-MM-dd HH:mm} for '{activity.Name}'.");
                return null;
            }

            var takenIds = db.ActivitySet
                                        .Where(a => a.MeetingId != null && a.MeetingId != "")
                                        .Select(a => a.MeetingId)
                                        .ToArray();

            var candidates = transcripts
                                        .Where(t => !string.IsNullOrWhiteSpace(t.Id) && !takenIds.Contains(t.Id))
                                        .Where(t => (t.Participants ?? new List<string>())
                                            .Any(p => !string.IsNullOrWhiteSpace(p) && contactEmails.Contains(p.Trim().ToLowerInvariant())))

                                        .OrderBy(t => IsPairedEvent(activity, t) ? 0 : 1)

                                        .ThenBy(t => MinutesApart(centre, ParseTranscriptDate(t.DateString)))
                                        .ToArray();

            if (candidates.Length == 0)
            {
                App.Log.Info($"FindMeetingIdForActivity: no Fireflies meeting in the window has {string.Join(" / ", contactEmails)} among its participants (searched {transcripts.Count} transcripts) for '{activity.Name}'.");
                return null;
            }

            var best = candidates[0];
            var offBy = MinutesApart(centre, ParseTranscriptDate(best.DateString));
            App.Log.Info($"FindMeetingIdForActivity: '{activity.Name}' → Fireflies meeting '{best.Title}' ({best.Id}) at {best.DateString}, {offBy:F0} min ({offBy / 1440:F1} days) from the planned time. Candidates for this contact: {candidates.Length}.");
            return best.Id;
        }
        catch (Exception ex)
        {

            App.Log.Error($"FindMeetingIdForActivity failed for '{activity?.Name}'", ex);
            return null;
        }
    }

    private static bool IsPairedEvent(Activity activity, FirefliesDto.Transcripts.Transcript t)
    {
        var keys = new[] { t.CalId, t.CalendarId }.Where(k => !string.IsNullOrWhiteSpace(k)).ToArray();
        if (keys.Contains(activity.MeetingCalendarId) || keys.Contains(activity.MeetingExternalEventId))
            return true;

        var link = FirefliesWebhookHandler.NormalizedMeetingLink(t.MeetingLink);
        return link != null && link == FirefliesWebhookHandler.NormalizedMeetingLink(activity.MeetingOnlineUrl);
    }

    internal const int MaxHourShift = 2;

    internal const int HourShiftPenaltyMinutes = 5;

    internal static double MinutesApart(DateTime plannedTo, DateTime localStart, int maxHourShift = MaxHourShift)
    {
        var best = double.MaxValue;

        for (var k = -maxHourShift; k <= maxHourShift; k++)
        {
            var diff = Math.Abs((plannedTo.AddHours(k) - localStart).TotalMinutes)
                                               + HourShiftPenaltyMinutes * Math.Abs(k);
            if (diff < best)
                best = diff;
        }

        return best;
    }

    internal static Activity[] RankCandidates(AppDatabase db, IEnumerable<Activity> candidates, DateTime localStart)
    {
        var all = (candidates ?? Enumerable.Empty<Activity>()).Where(a => a != null).ToArray();

        return all
                            .OrderBy(a => IsDecoyFollowUp(a, all, localStart) ? 1 : 0)
                            .ThenBy(a => CandidateRank(db, a, localStart))
                            .ThenBy(a => a.PlannedTo.HasValue ? MinutesApart(a.PlannedTo.Value, localStart) : double.MaxValue)
                            .ToArray();
    }

    private const int CreatedAfterGraceMinutes = 15;

    private static readonly DateTime DateCreatedFloor = new DateTime(2000, 1, 1);

    private const int MaxLineageDepth = 10;

    internal static int CandidateRank(AppDatabase db, Activity a, DateTime localStart)
    {
        int rank;

        if (ActivityStatus.ExpectsRecordingSoon(db, a))
            rank = 0;
        else if (AiOwnership.IsOpen(a.ActivityState)
                                 && (!a.PlannedTo.HasValue || a.PlannedTo.Value <= localStart.AddHours(MaxHourShift)))
            rank = 1;
        else
            rank = 2;

        if (CreatedAfterCallStart(a, localStart))
            rank += 1;

        return rank;
    }

    internal static bool CreatedAfterCallStart(Activity a, DateTime localStart) =>
                a.DateCreated > DateCreatedFloor
                && a.DateCreated > localStart.AddMinutes(CreatedAfterGraceMinutes);

    internal static bool PlannedAfterCallStart(Activity a, DateTime localStart) =>
                AiOwnership.IsOpen(a.ActivityState)
                && a.PlannedTo.HasValue
                && a.PlannedTo.Value > localStart.AddHours(MaxHourShift);

    internal static bool IsPbxCall(Activity a) =>
                !string.IsNullOrWhiteSpace(a.VoipCallId) || a.Source == ActivitySource.Voip;

    internal static string ForeignPartyEmail(Activity a, string[] participantEmails)
    {
        if (participantEmails == null || participantEmails.Length == 0)
            return null;

        var own = DealContacts.EmailsOf(a);

        if (own.Length == 0 || own.Any(e => participantEmails.Contains(e)))
            return null;

        return own[0];
    }

    internal static string RejectionReason(Activity a, DateTime localStart, string[] participantEmails = null)
    {
        if (CreatedAfterCallStart(a, localStart))
            return $"created {a.DateCreated:MM-dd HH:mm}, after the call started";
        if (PlannedAfterCallStart(a, localStart))
            return $"open and planned {a.PlannedTo:MM-dd HH:mm}, after the call started";
        if (IsPbxCall(a))
            return $"placed through the PBX (call id '{a.VoipCallId}'), its recording comes from the PBX, not from Fireflies";
        var foreign = ForeignPartyEmail(a, participantEmails);
        if (foreign != null)
            return $"belongs to {foreign}, who was not on this call";
        return null;
    }

    private static bool IsDecoyFollowUp(Activity a, Activity[] all, DateTime localStart) =>
                IsFollowUpOfCandidate(a, all)
                && !(a.DateCreated > DateCreatedFloor && a.DateCreated < localStart.AddHours(-MaxHourShift));

    private static bool IsFollowUpOfCandidate(Activity a, Activity[] all)
    {
        var seen = new HashSet<Guid>();
        var parent = a.PreviousActivity;

        for (var depth = 0; parent != null && depth < MaxLineageDepth; depth++)
        {
            if (!seen.Add(parent.Id))
                break;

            if (all.Any(c => c.Id == parent.Id))
                return true;

            parent = parent.PreviousActivity;
        }

        return false;
    }

    internal static string DescribeCandidate(AppDatabase db, Activity a, Activity[] all, DateTime localStart)
    {
        var apart = a.PlannedTo.HasValue
                            ? $"{MinutesApart(a.PlannedTo.Value, localStart):F0} min"
                            : "no planned time";

        return $"'{a.Name}' @{a.PlannedTo:MM-dd HH:mm}/{a.ActivityState?.Code}"
                               + $"/rank {CandidateRank(db, a, localStart)}/{apart}"
                               + (IsDecoyFollowUp(a, all, localStart) ? "/follow-up of another candidate"
                                  : IsFollowUpOfCandidate(a, all) ? "/scheduled follow-up of another candidate" : "");
    }

    private static DateTime ParseTranscriptDate(string dateString)
    {
        if (DateTime.TryParse(dateString, System.Globalization.CultureInfo.InvariantCulture,
                                System.Globalization.DateTimeStyles.AdjustToUniversal, out var utc))
            return BusinessTimeZone.FromUtc(utc);

        return DateTime.MinValue;
    }

}

public static class BusinessTimeZone
{
    private static readonly string[] Ids = { "Europe/Prague", "Central Europe Standard Time" };

    private static TimeZoneInfo _current;

    public static TimeZoneInfo Current => _current ??= Resolve();

    public static DateTime FromUtc(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, Current);

    private static TimeZoneInfo Resolve()
    {
        foreach (var id in Ids)
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception ex)
            {
                App.Log.Debug($"BusinessTimeZone: time zone id '{id}' is not known to this system ({ex.GetType().Name}).");
            }
        }

        App.Log.Warning($"BusinessTimeZone: none of [{string.Join(", ", Ids)}] is known to this system, falling back to the server's local time zone '{TimeZoneInfo.Local.Id}'.");
        return TimeZoneInfo.Local;
    }
}
