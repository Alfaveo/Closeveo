namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class CallLinker
{

    private static readonly TimeSpan OutboundMatchWindow = TimeSpan.FromHours(24);

    internal static List<Activity> RankOutbound(IEnumerable<Activity> candidates, DateTime now)
    {
        var list = (candidates ?? Enumerable.Empty<Activity>()).ToList();
        return list
            .OrderBy(a => a.PlannedTo.HasValue && a.PlannedTo.Value > now.AddHours(1) ? 1 : 0)

            .ThenBy(a => a.PreviousActivity != null && list.Any(o => o != a && o.Id == a.PreviousActivity.Id) ? 1 : 0)
            .ThenBy(a => a.PlannedTo.HasValue ? Math.Abs((a.PlannedTo.Value - now).TotalMinutes) : double.MaxValue)
            .ToList();
    }

    internal sealed class PassiveTarget
    {
        public bool CreateActivity;
        public Deal Deal;
        public Contact Contact;
        public Company Company;
    }

    internal static PassiveTarget TargetOf(IntakePlacement.Result placed)
    {
        if (placed == null)
            return new PassiveTarget();
        switch (placed.Outcome)
        {
            case IntakePlacement.Outcome.NewInquiry:
            case IntakePlacement.Outcome.LinkedInquiry:
            case IntakePlacement.Outcome.ActivityOnDeal:
                return new PassiveTarget { CreateActivity = true, Deal = placed.Deal, Contact = placed.Contact, Company = placed.Company };
            case IntakePlacement.Outcome.ActivityOnContact:
                return new PassiveTarget { CreateActivity = true, Contact = placed.Contact, Company = placed.Company };

            default:
                return new PassiveTarget();
        }
    }

    internal static (string Number, bool IsOutbound) ResolveCallParty(string inboundCaller, string outboundCustomer,
        string rawFrom, string rawTo, bool fromIsOurs, bool toIsOurs)
    {
        if (!string.IsNullOrWhiteSpace(inboundCaller))
            return (inboundCaller.Trim(), false);
        if (!string.IsNullOrWhiteSpace(outboundCustomer))
            return (outboundCustomer.Trim(), true);

        var number = fromIsOurs ? (toIsOurs ? null : rawTo) : rawFrom;
        return (string.IsNullOrWhiteSpace(number) ? null : number.Trim(), fromIsOurs);
    }

    public sealed class PassiveCallResult
    {
        public Activity Activity;
        public bool Created;
        public bool Rejected;
        public IntakePlacement.Result Placement;
    }

    public static PassiveCallResult PlacePassiveCall(AppDatabase db, Guid? activityId, string callSid, string number,
        bool outbound, string namePrefix, string provider, AppUser fallbackOwner = null,
        Func<AppUser> lastResortOwner = null, bool allowExisting = true, Guid? excludeActivityId = null)
    {
        var tag = $"CallLinker[{provider}]";
        if (db == null)
            return new PassiveCallResult();

        var tenant = TenantMatch.TenantOf(db);
        var activities = TenantMatch.Activities(db);

        if (allowExisting)
        {
            if (activityId.HasValue)
            {
                var byId = activities.FirstOrDefault(a => a.Id == activityId.Value);
                if (byId != null && byId.Id != excludeActivityId)
                    return new PassiveCallResult { Activity = byId };
                if (byId == null)
                    App.Log.Warning($"{tag}: activity {activityId.Value} from the callback URL no longer exists");
            }

            if (!outbound && !string.IsNullOrWhiteSpace(callSid))
            {
                var bySid = activities.FirstOrDefault(a => a.VoipCallId == callSid);
                if (bySid != null && bySid.Id != excludeActivityId)
                    return new PassiveCallResult { Activity = bySid };
            }
        }

        var e164 = (number ?? "").Any(char.IsDigit) ? PhoneUtils.ToE164(number).Trim() : "";
        var guard = outbound ? null : InquiryIntakeGuard.EvaluateDeterministic(new InquiryIntakeGuard.Candidate
        {
            Phone = e164,
            Source = provider,
        }, MailboxUtils.OurDomains(db));

        var originText = Texts.In(tenant, () => provider == "Fireflies" ? App.Translations.Calls.OriginMeeting : App.Translations.Calls.OriginCall);
        var when = DateTime.Now.ToString("d. M. yyyy HH:mm");
        var note = Texts.In(tenant, () => App.Translations.Calls.InquiryFromRecordingUnknown, originText, when);

        var placed = IntakePlacement.Place(db, new IntakePlacement.Request
        {
            Channel = IntakePlacement.Channel.Passive,
            Origin = tag,
            Tenant = tenant,
            SourceName = provider,

            SourceDetail = $"{provider} / recording",
            Phone = e164,
            Title = string.IsNullOrWhiteSpace(e164) ? $"{provider} {when}" : "",
            Message = note,
            Guard = guard,
            Owner = fallbackOwner,
        });

        var target = TargetOf(placed);
        if (!target.CreateActivity)
            return new PassiveCallResult { Rejected = placed.Outcome == IntakePlacement.Outcome.Rejected, Placement = placed };

        if (allowExisting)
        {
            var existing = FindRecentCallActivity(db, activities, target.Contact?.Id, target.Deal?.Id, outbound, excludeActivityId);
            if (existing != null)
            {
                App.Log.Info($"{tag}: attaching {(outbound ? "outbound" : "incoming")} call '{(string.IsNullOrWhiteSpace(e164) ? "-" : e164)}' to existing activity '{existing.Name}'");
                if (string.IsNullOrWhiteSpace(existing.VoipCallId) && !string.IsNullOrWhiteSpace(callSid))
                    existing.VoipCallId = callSid;
                return new PassiveCallResult { Activity = existing, Created = false, Placement = placed };
            }
        }

        var owner = fallbackOwner ?? target.Deal?.Owner ?? target.Contact?.Owner ?? placed.Owner ?? lastResortOwner?.Invoke();
        if (owner == null)
        {
            App.Log.Error($"{tag}: call with '{(string.IsNullOrWhiteSpace(e164) ? "unknown number" : e164)}' (CallSid '{callSid}') placed as {placed.Outcome}, but no owner could be resolved - not creating an activity");
            return new PassiveCallResult { Placement = placed };
        }

        var partyName = target.Contact != null
            ? $"{target.Contact.Name} {target.Contact.Surname}".Trim()
            : target.Deal?.Name;
        if (string.IsNullOrWhiteSpace(partyName))
            partyName = string.IsNullOrWhiteSpace(e164) ? "unknown number" : e164;

        var created = db.ActivitySet.Add(new Activity
        {
            Name = $"{namePrefix} - {partyName}",
            Description = "",
            Type = ActivityType.PhoneCall,
            ActivityState = ActivityState.CLOSE,
            AssignedTo = owner,
            Contact = target.Contact,
            Company = target.Company,
            Deal = target.Deal,
            Tenant = tenant,
            VoipCallId = callSid ?? "",
            PlannedTo = DateTime.Now,
            Source = ActivitySource.Voip,
        });

        App.Log.Info($"{tag}: created activity '{created.Name}' ({placed.Outcome}, CallSid '{callSid}')");
        return new PassiveCallResult { Activity = created, Created = true, Placement = placed };
    }

    internal static bool IsSameParty(Activity activity, Guid? contactId, Guid? dealId)
    {
        var own = activity?.Contact?.Id;
        if (own != null && contactId != null)
            return own == contactId;
        return dealId != null && activity?.Deal?.Id == dealId;
    }

    private static Activity FindRecentCallActivity(AppDatabase db, IQueryable<Activity> activities,
        Guid? contactId, Guid? dealId, bool outbound, Guid? excludeActivityId)
    {
        if (contactId == null && dealId == null)
            return null;

        if (!outbound)
        {
            var since = DateTime.Now.AddHours(-2);
            return activities
                .Where(a => a.PlannedTo.HasValue && a.PlannedTo.Value >= since
                            && a.Type == ActivityType.PhoneCall
                            && (a.VoipCallId == null || a.VoipCallId == ""))
                .AsEnumerable()
                .Where(a => a.Id != excludeActivityId)
                .Where(a => IsSameParty(a, contactId, dealId))
                .Where(a => !a.AudioRecording.HasAnyRevision())
                .OrderByDescending(a => a.PlannedTo)
                .FirstOrDefault();
        }

        var outSince = DateTime.Now - OutboundMatchWindow;
        var candidates = activities
            .Where(a => a.Type == ActivityType.PhoneCall
                        && a.ActivityState != ActivityState.CANCEL
                        && ((a.PlannedTo.HasValue && a.PlannedTo.Value >= outSince)
                            || a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI))
            .AsEnumerable()
            .Where(a => a.Id != excludeActivityId)
            .Where(a => IsSameParty(a, contactId, dealId))
            .Where(a => !ActivityEvidence.HasAnyRecording(db, a) || ActivityEvidence.AwaitsNewRecording(db, a))
            .ToList();
        return RankOutbound(candidates, DateTime.Now).FirstOrDefault();
    }
}
