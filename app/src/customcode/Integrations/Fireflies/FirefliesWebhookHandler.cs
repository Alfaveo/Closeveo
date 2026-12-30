namespace Closeveo;

using System;
using System.Collections.Generic;

public static class FirefliesWebhookHandler
{

    private const int MatchWindowDays = 14;

    private const int MaxDeliveriesPerMeeting = 5;

    public static WebhookIntake.Result Handle(AppDatabase db, string payloadJson)
    {
        var webhook = FirefliesUtils.DeserializeWebhook(payloadJson);

        App.Log.Info($"Incoming Fireflies webhook: MeetingId: {webhook.MeetingId}, EventType: {webhook?.Event ?? ""}");

        if (db.WebhookHistorySet.Any(w => w.MeetingId == webhook.MeetingId
                                && w.EventType == (webhook.Event ?? "")
                                && (w.State == null || !w.State.StartsWith("Error"))))
        {
            App.Log.Warning($"Meeting id: {webhook.MeetingId} already processed event '{webhook.Event}', skipping duplicate");
            return WebhookIntake.Result.Done("Duplicate webhook");
        }

        if (db.WebhookHistorySet.Where(w => w.MeetingId == webhook.MeetingId).Count() >= MaxDeliveriesPerMeeting)
        {
            App.Log.Warning($"Meeting id: {webhook.MeetingId} exceeded limit");
            return WebhookIntake.Result.Failed("Meeting exceeded limit");
        }

        var newWebhook = db.WebhookHistorySet.Add(new WebhookHistory
        {
            MeetingId = webhook.MeetingId,
            EventType = webhook.Event ?? "",

            Source = WebhookLog.SourceFireflies,
            ExternalId = webhook.MeetingId ?? "",
            ReceivedAt = DateTime.Now,
        });

        newWebhook.State = "Received";
        db.SaveChanges();

        if (webhook.Event != "meeting.summarized" && webhook.Event != "meeting.transcribed")
        {
            newWebhook.State = "Unwanted type";
            db.SaveChanges();
            return WebhookIntake.Result.Done("Success, but unwanted type");
        }

        try
        {
            return Process(db, webhook, newWebhook);
        }
        catch (Exception ex)
        {

            App.Log.Error("Error processing Fireflies webhook", ex);
            try
            {
                newWebhook.State = $"Error: {ex.Message}";
                db.SaveChanges();
            }
            catch (Exception saveEx)
            {
                App.Log.Warning($"Failed to write the error into WebhookHistory: {saveEx.Message}");
            }
            return WebhookIntake.Result.Failed("Error");
        }
    }

    private static WebhookIntake.Result Process(AppDatabase db, FirefliesDto.Webhook webhook, WebhookHistory newWebhook)
    {

        var response = FirefliesUtils.ExecuteWithTokenFallback<FirefliesDto.AssignMeeting.DataDto>(
                            db, FirefliesQueries.AssignMeeting, new { Id = webhook.MeetingId }, null, out _);

        if (response?.Transcript?.Id == null)
        {
            App.Log.Warning("Webhook: Fireflies API returned null or empty transcript");
            newWebhook.State = "Error: Fireflies returned an empty transcript";
            db.SaveChanges();
            return WebhookIntake.Result.Failed("Empty transcript");
        }

        var transcript = response.Transcript;

        newWebhook.Name = transcript.Title;
        newWebhook.ReceivedAt = DateTimeOffset.FromUnixTimeMilliseconds(transcript.Date).ToLocalTime().DateTime;

        var participantEmails = NormalizedEmails(transcript.Participants);
        newWebhook.Participants = string.Join(", ", participantEmails.Distinct());

        db.SaveChanges();

        App.Log.Info($"Downloaded fireflies info for meeting: '{transcript.Title}' Summary status: {transcript.MeetingInfo?.SummaryStatus}");
        newWebhook.State = $"Summary {transcript.MeetingInfo?.SummaryStatus}";
        db.SaveChanges();

        var meetingOrganizer = ResolveOrganizer(db, transcript, participantEmails);
        if (meetingOrganizer == null)
        {
            App.Log.Warning($"Could not find organizer for meeting '{transcript.Title}' and there is no CRM user at all");
            newWebhook.State = "Error: the meeting organizer is not a CRM user";
            db.SaveChanges();
            return WebhookIntake.Result.Failed("Organizer not found");
        }

        App.Log.Info($"Assigned Fireflies meeting '{transcript.Title}' to {meetingOrganizer.Name}");
        newWebhook.ParsedUser = meetingOrganizer;

        var utcStart = DateTime.Parse(transcript.DateString, null, System.Globalization.DateTimeStyles.AdjustToUniversal);

        var localStart = BusinessTimeZone.FromUtc(utcStart);

        var noConversation = FirefliesUtils.NoConversationReason(transcript.MeetingInfo?.SilentMeeting, transcript.Speakers);

        var assignedActivity = MatchByCalendarId(db, webhook, transcript, localStart, participantEmails)
                            ?? MatchByParticipants(db, transcript, localStart, participantEmails)
                            ?? CreateActivityForMeeting(db, webhook, transcript, localStart, participantEmails, meetingOrganizer);

        if (assignedActivity == null)
        {
            App.Log.Info($"Fireflies: meeting '{transcript.Title}' rejected by antispam, nothing stored");
            newWebhook.State = "Rejected by antispam";
            db.SaveChanges();
            return WebhookIntake.Result.Done("Rejected by antispam");
        }

        App.Log.Info($"Assigned activity '{assignedActivity.Name}' to transcript '{transcript.Title}'");
        newWebhook.ParsedActivity = assignedActivity;

        if (string.IsNullOrWhiteSpace(assignedActivity.MeetingId) || ActivityEvidence.AwaitsNewRecording(db, assignedActivity))
            assignedActivity.MeetingId = webhook.MeetingId;
        db.SaveChanges();

        if (noConversation != null)
        {
            var recorded = FirefliesUtils.RecordNoConversation(db, assignedActivity, noConversation);
            App.Log.Warning($"Fireflies meeting '{transcript.Title}' has no conversation ({noConversation}) - no audio downloaded; "
                + (recorded ? $"'{assignedActivity.Name}' recorded as a meeting without a conversation." : $"'{assignedActivity.Name}' already has evidence, left as it is."));
            newWebhook.State = $"No conversation: {noConversation}";
            db.SaveChanges();
            return WebhookIntake.Result.Done($"No conversation ({noConversation}) - recorded without audio");
        }

        if (string.IsNullOrWhiteSpace(transcript.Id))
            return WebhookIntake.Result.Done("Successful, but no transcript id so no audio was downloaded");

        if (ActivityEvidence.HasAnyRecording(db, assignedActivity))
        {
            App.Log.Info($"Activity '{assignedActivity.Name}' already has an audio recording, skipping Fireflies download");
            return WebhookIntake.Result.Done("Success, audio already present");
        }

        App.Log.Info($"Queueing GetAudioFromFireflies (summary status '{transcript.MeetingInfo?.SummaryStatus ?? "n/a"}' ignored by design)");

        EngineQueue.ScheduleCommand(db, EngineQueue.CmdGetAudioFromFireflies,
            EngineQueue.FirefliesPayload(transcript.Id, assignedActivity, meetingOrganizer),
            DateTime.Now, assignedActivity);
        return WebhookIntake.Result.Done("Success");
    }

    private static AppUser ResolveOrganizer(AppDatabase db, FirefliesDto.AssignMeeting.TranscriptDto transcript,
    string[] participantEmails)
    {
        var organizerEmails = new[] { transcript.OrganizerEmail, transcript.HostEmail };

        var organizer = db.AppUserSet.FirstOrDefault(u =>
                            organizerEmails.Contains(u.Email) || organizerEmails.Contains(u.MicrosoftEmail));

        if (organizer == null && transcript.WorkspaceUsers?.Any() == true)
        {
            var firstUserEmail = transcript.WorkspaceUsers.First();
            organizer = db.AppUserSet.FirstOrDefault(u => u.Email == firstUserEmail || u.MicrosoftEmail == firstUserEmail);
        }

        if (organizer != null)
            return organizer;

        organizer = db.AppUserSet.AsEnumerable()
                .FirstOrDefault(u => participantEmails.Contains((u.Email ?? "").Trim().ToLowerInvariant())
                                  || participantEmails.Contains((u.MicrosoftEmail ?? "").Trim().ToLowerInvariant()))
            ?? db.AppUserSet.AsEnumerable().OrderBy(u => u.Name).FirstOrDefault();

        if (organizer != null)
            App.Log.Warning($"Fireflies: the host of '{transcript.Title}' ({transcript.OrganizerEmail ?? transcript.HostEmail ?? "-"}) is not a CRM user — the meeting goes to {organizer.Name}");

        return organizer;
    }

    private static Activity MatchByCalendarId(AppDatabase db, FirefliesDto.Webhook webhook,
                FirefliesDto.AssignMeeting.TranscriptDto transcript, DateTime localStart, string[] participantEmails)
    {
        var calendarKeys = new[] { transcript.CalId, transcript.CalendarId, webhook.MeetingId }
                            .Where(k => !string.IsNullOrWhiteSpace(k))
                            .ToArray();

        App.Log.Info($"Fireflies: '{transcript.Title}' calendar identity: cal_id '{transcript.CalId ?? "-"}', calendar_id '{transcript.CalendarId ?? "-"}', "
            + $"type '{transcript.CalendarType ?? "-"}', link '{transcript.MeetingLink ?? "-"}'.");

        var found = calendarKeys.Length == 0
                            ? null
                            : db.ActivitySet.FirstOrDefault(a => a.MeetingId != null && calendarKeys.Contains(a.MeetingId));
        if (found != null)
        {

            var source = found.MeetingId == webhook.MeetingId
                                        ? "claimed by an earlier event of this same meeting — the original decision was made by calendar or participant matching"
                                        : "from the calendar (Outlook)";
            App.Log.Info($"Matched activity '{found.Name}' to transcript '{transcript.Title}' by calendar id ({source})");
            return found;
        }

        var from = localStart.AddDays(-MatchWindowDays);
        var to = localStart.AddDays(MatchWindowDays);
        var paired = db.ActivitySet
                            .Where(a => a.PlannedTo.HasValue
                                        && a.PlannedTo.Value >= from && a.PlannedTo.Value <= to
                                        && (a.Type == ActivityType.Meeting || a.Type == ActivityType.PhoneCall)
                                        && a.ActivityState != ActivityState.CANCEL
                                        && ((a.MeetingCalendarId != null && a.MeetingCalendarId != "")
                                            || (a.MeetingExternalEventId != null && a.MeetingExternalEventId != "")
                                            || (a.MeetingOnlineUrl != null && a.MeetingOnlineUrl != "")))
                            .AsEnumerable()

                            .Where(a => (string.IsNullOrWhiteSpace(a.MeetingId) || ActivityEvidence.AwaitsNewRecording(db, a))
                                        && !ActivityEvidence.HasCallEvidence(db, a))
                            .ToArray();

        var byEvent = calendarKeys.Length == 0
                            ? new Activity[0]
                            : paired.Where(a => calendarKeys.Contains(a.MeetingCalendarId) || calendarKeys.Contains(a.MeetingExternalEventId)).ToArray();
        var link = NormalizedMeetingLink(transcript.MeetingLink);
        var byLink = link == null
                            ? new Activity[0]
                            : paired.Where(a => NormalizedMeetingLink(a.MeetingOnlineUrl) == link).ToArray();

        foreach (var (candidates, how) in new[] { (byEvent, "the paired calendar event"), (byLink, "the meeting's join link") })
        {
            var refused = candidates
                                        .Select(a => new { Activity = a, Reason = FirefliesUtils.RejectionReason(a, localStart, participantEmails) })
                                        .Where(x => x.Reason != null)
                                        .ToArray();
            if (refused.Length > 0)
                App.Log.Info($"Fireflies: {refused.Length} activity(ies) with {how} refused for '{transcript.Title}': "
                    + $"[{string.Join(", ", refused.Select(x => $"'{x.Activity.Name}' — {x.Reason}"))}].");

            var best = candidates
                                        .Where(a => FirefliesUtils.RejectionReason(a, localStart, participantEmails) == null)
                                        .OrderBy(a => FirefliesUtils.MinutesApart(a.PlannedTo.Value, localStart))
                                        .FirstOrDefault();
            if (best == null)
                continue;

            App.Log.Info($"Matched activity '{best.Name}' (state {best.ActivityState?.Code}, planned {best.PlannedTo:yyyy-MM-dd HH:mm}) to transcript "
                + $"'{transcript.Title}' by {how} — {FirefliesUtils.MinutesApart(best.PlannedTo.Value, localStart):F0} min from the actual start.");
            return best;
        }

        return null;
    }

    internal static string NormalizedMeetingLink(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        var s = Uri.UnescapeDataString(url.Trim()).ToLowerInvariant();
        var cut = s.IndexOfAny(new[] { '?', '#' });
        if (cut >= 0)
            s = s.Substring(0, cut);
        var scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
            s = s.Substring(scheme + 3);
        s = s.TrimEnd('/');

        return s.Contains('/') ? s : null;
    }

    private static Activity MatchByParticipants(AppDatabase db, FirefliesDto.AssignMeeting.TranscriptDto transcript,
                DateTime localStart, string[] participantEmails)
    {
        if (participantEmails.Length == 0)
            return null;

        var from = localStart.AddDays(-MatchWindowDays);
        var to = localStart.AddDays(MatchWindowDays);

        var open = db.ActivitySet
                            .Where(a => a.PlannedTo.HasValue
                                        && a.PlannedTo.Value >= from && a.PlannedTo.Value <= to
                                        && (a.Type == ActivityType.Meeting || a.Type == ActivityType.PhoneCall)
                                        && a.ActivityState != ActivityState.CANCEL)
                            .AsEnumerable()

                            .Where(a => string.IsNullOrWhiteSpace(a.MeetingId) || ActivityEvidence.AwaitsNewRecording(db, a))

                            .Where(a => !ActivityEvidence.HasCallEvidence(db, a))
                            .ToArray();

        var forThisContact = open

                            .Where(a => DealContacts.EmailsOf(a).Any(e => participantEmails.Contains(e)))
                            .ToArray();

        var rejected = forThisContact
                            .Select(a => new { Activity = a, Reason = FirefliesUtils.RejectionReason(a, localStart, participantEmails) })
                            .Where(x => x.Reason != null)
                            .ToArray();
        if (rejected.Length > 0)
            App.Log.Info($"Fireflies: {rejected.Length} candidate(s) for this contact refused outright for '{transcript.Title}' "
                + $"(call start {localStart:yyyy-MM-dd HH:mm}): [{string.Join(", ", rejected.Select(x => $"'{x.Activity.Name}' — {x.Reason}"))}].");

        forThisContact = forThisContact
            .Where(a => FirefliesUtils.RejectionReason(a, localStart, participantEmails) == null)
            .ToArray();

        var byParticipant = FirefliesUtils.RankCandidates(db, forThisContact, localStart);
        if (byParticipant.Length == 0)
            return null;

        var best = byParticipant[0];
        var offBy = FirefliesUtils.MinutesApart(best.PlannedTo.Value, localStart);
        var rawOffBy = Math.Abs((best.PlannedTo.Value - localStart).TotalMinutes);
        App.Log.Info($"Matched activity '{best.Name}' (type {best.Type?.Code}, state {best.ActivityState?.Code}, planned {best.PlannedTo:yyyy-MM-dd HH:mm}, rank {FirefliesUtils.CandidateRank(db, best, localStart)}) to transcript '{transcript.Title}' by participant e-mail — {offBy:F0} min after the hour shift, {rawOffBy:F0} min raw ({rawOffBy / 1440:F1} days) from the actual start. Candidates for this contact: {byParticipant.Length} [{string.Join(", ", byParticipant.Take(5).Select(c => FirefliesUtils.DescribeCandidate(db, c, forThisContact, localStart)))}].");
        return best;
    }

    private static Activity CreateActivityForMeeting(AppDatabase db, FirefliesDto.Webhook webhook,
        FirefliesDto.AssignMeeting.TranscriptDto transcript, DateTime localStart,
        string[] participantEmails, AppUser meetingOrganizer)
    {
        LogNearbyCandidates(db, transcript, localStart, participantEmails);

        var tenant = TenantMatch.TenantOf(db) ?? meetingOrganizer?.HomeTenant ?? meetingOrganizer?.CurrentTenant;
        var ourEmails = TenantMatch.Users(db).AsEnumerable()
            .SelectMany(u => new[] { u.Email, u.MicrosoftEmail })
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.Trim().ToLowerInvariant())
            .ToHashSet();
        var ownDomains = MailboxUtils.OurDomains(db);
        var people = participantEmails
            .Where(e => !e.EndsWith("@fireflies.ai", StringComparison.Ordinal))
            .ToArray();
        var outside = people
            .Where(e => !ourEmails.Contains(e) && !ownDomains.Contains(e.Substring(e.LastIndexOf('@') + 1)))
            .ToArray();

        var baseName = string.IsNullOrWhiteSpace(transcript.Title) ? "Meeting" : transcript.Title.Trim();
        var ourMeeting = people.Length > 0 && outside.Length == 0;
        var placed = ourMeeting ? null
            : PlaceMeeting(db, tenant, baseName, localStart, outside, ownDomains, meetingOrganizer);
        var target = ourMeeting ? new CallLinker.PassiveTarget { CreateActivity = true } : CallLinker.TargetOf(placed);
        if (!target.CreateActivity)
            return null;

        if (target.Deal != null && target.Contact != null && DealContacts.Add(db, target.Deal, target.Contact))
            App.Log.Info($"Fireflies: contact '{target.Contact.Name} {target.Contact.Surname}' added to deal '{target.Deal.Name}' as a further contact");

        var created = db.ActivitySet.Add(new Activity
        {
            Name = ActivityUtils.ComposeActivityName(baseName, target.Deal, target.Contact),
            Description = "",
            Type = ActivityType.Meeting,
            ActivityState = ActivityState.CLOSE,
            AssignedTo = meetingOrganizer,
            Contact = target.Contact,
            Company = target.Company,
            Deal = target.Deal,
            Tenant = tenant,
            PlannedTo = localStart,
            MeetingId = webhook.MeetingId,
        });
        db.SaveChanges();

        App.Log.Info($"Fireflies: created activity '{created.Name}' ({placed?.Outcome.ToString() ?? "our own people only"}) for '{transcript.Title}' ({localStart:yyyy-MM-dd HH:mm}), "
            + $"deal: {target.Deal?.Name ?? "-"}, contact: {target.Contact?.Email ?? "-"}, owner {meetingOrganizer.Name}.");
        return created;
    }

    private static IntakePlacement.Result PlaceMeeting(AppDatabase db, Tenant tenant, string baseName, DateTime localStart,
        string[] outside, HashSet<string> ownDomains, AppUser meetingOrganizer)
    {
        var candidates = outside.Select(email =>
        {
            var resolution = IntakeResolver.Resolve(db, tenant, email, null);
            var guard = InquiryIntakeGuard.EvaluateDeterministic(new InquiryIntakeGuard.Candidate
            {
                Name = email,
                Email = email,
                Message = baseName,
                Source = "Fireflies",
            }, ownDomains);
            return new CalendarSync.AttendeeCandidate
            {
                Email = email,
                Known = resolution.Known,
                HasLiveDeal = resolution.LiveDeals.Count > 0,
                Rejected = guard.IsRejected,
                Resolution = resolution,
                Guard = guard,
            };
        }).ToList();

        var chosen = CalendarSync.PickPrimaryAttendee(candidates);
        var guardDecision = chosen?.Guard ?? InquiryIntakeGuard.EvaluateDeterministic(new InquiryIntakeGuard.Candidate
        {
            Name = baseName,
            Message = baseName,
            Source = "Fireflies",
        }, ownDomains);

        var originText = Texts.In(tenant, () => App.Translations.Calls.OriginMeeting);
        var when = localStart.ToString("d. M. yyyy HH:mm");
        var note = Texts.In(tenant, () => App.Translations.Calls.InquiryFromRecordingUnknown, originText, when);
        if (outside.Length > 0)
            note += "\n" + string.Join(", ", outside);

        return IntakePlacement.Place(db, new IntakePlacement.Request
        {
            Channel = IntakePlacement.Channel.Passive,
            Origin = "Fireflies",
            Tenant = tenant,
            SourceName = "Fireflies",
            SourceDetail = "Fireflies / recording",
            Email = chosen?.Email ?? "",
            Title = string.IsNullOrWhiteSpace(chosen?.Email) ? baseName : "",
            Subject = baseName,
            Message = note,
            Guard = guardDecision,
            Owner = meetingOrganizer,
            Known = chosen?.Resolution,
        });
    }

    private static void LogNearbyCandidates(AppDatabase db, FirefliesDto.AssignMeeting.TranscriptDto transcript,
                DateTime localStart, string[] participantEmails)
    {
        var nearby = db.ActivitySet
                            .Where(a => a.PlannedTo.HasValue
                                        && a.PlannedTo.Value >= localStart.Date.AddDays(-1)
                                        && a.PlannedTo.Value < localStart.Date.AddDays(2)
                                        && (a.Type == ActivityType.Meeting || a.Type == ActivityType.PhoneCall))
                            .AsEnumerable()
                            .OrderBy(a => FirefliesUtils.MinutesApart(a.PlannedTo.Value, localStart))
                            .Take(5)
                            .Select(a => $"'{a.Name}' @{a.PlannedTo:yyyy-MM-dd HH:mm} ({FirefliesUtils.MinutesApart(a.PlannedTo.Value, localStart):F0} min off after the hour shift, {Math.Abs((a.PlannedTo.Value - localStart).TotalMinutes):F0} min raw"
                                         + $", contact={a.Contact?.Email ?? a.Deal?.Contact?.Email ?? "-"}"
                                         + $", meetingId={(string.IsNullOrWhiteSpace(a.MeetingId) ? "none" : "already set")}"
                                         + $", state={a.ActivityState?.Code ?? "-"})")
                            .ToArray();

        App.Log.Info($"Fireflies: no activity matched '{transcript.Title}' ({localStart:yyyy-MM-dd HH:mm}) by participant e-mail. "
            + $"Participants: {(participantEmails.Length == 0 ? "(none returned by Fireflies)" : string.Join(", ", participantEmails))}. "
            + $"Nearest activities, NOT used: {(nearby.Length == 0 ? "none within a day either side" : string.Join(" | ", nearby))}.");
    }

    private static string[] NormalizedEmails(List<string> participants) =>
                (participants ?? new List<string>())
                    .Where(e => !string.IsNullOrWhiteSpace(e))
                    .Select(e => e.Trim().ToLowerInvariant())
                    .ToArray();
}
