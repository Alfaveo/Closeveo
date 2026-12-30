namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class DealHygiene
{
    private static readonly string[] PostSaleNameMarkers =
    {
        "kick-off", "kickoff", "kick off", "onboarding", "předání", "predani",
        "handover", "implementace", "nastavení", "nastaveni", "faktur", "erp",
    };

    public static bool IsPreservedOnClose(Activity activity)
    {
        if (activity == null)
            return true;
        if (activity.Type == ActivityType.API)
            return true;
        var da = activity.DefaultActivity;
        if (da != null && da.StepOperation == StepOperation.API_CALL)
            return true;
        if (EngineQueue.DescribeOperationFor(activity) == EngineQueue.OpGenerateLossWinReason)
            return true;

        var name = (activity.Name ?? "").Trim();
        if (name.Length > 0 && PostSaleNameMarkers.Any(m => name.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0))
            return true;

        return false;
    }

    public static int CloseOpenSalesActivities(AppDatabase db, Deal deal, Guid? exceptActivityId = null,
        ICollection<Guid> exceptDocumentIds = null)
    {
        if (db == null || deal == null)
            return 0;
        if (deal.DealStage != DealStage._7WON && deal.DealStage != DealStage._9LOST)
            return 0;

        foreach (var draft in db.GeneratedDocumentSet.Where(d => d.Deal == deal && d.DocumentStatus == DocumentStatus.NEW).ToList())
        {
            if (exceptDocumentIds != null && exceptDocumentIds.Contains(draft.Id))
                continue;
            try { DocumentFlow.CancelDraft(db, draft, $"deal moved to {deal.DealStage?.Code}"); }
            catch (Exception ex) { App.Log.Warning($"DealHygiene: draft '{draft.DocumentNumber}' could not be cancelled ({ex.Message})."); }
        }

        var open = db.ActivitySet
            .Where(a => a.Deal == deal && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI))
            .ToList();

        var closed = 0;
        foreach (var act in open)
        {
            if (exceptActivityId.HasValue && act.Id == exceptActivityId.Value)
                continue;
            if (IsPreservedOnClose(act))
                continue;

            AiOwnership.Release(db, act, $"deal moved to {deal.DealStage?.Code}", save: false);

            var target = act.CanChangeState(ActivityState.CANCEL) ? ActivityState.CANCEL
                       : act.CanChangeState(ActivityState.CLOSE) ? ActivityState.CLOSE
                       : null;
            if (target == null)
                continue;

            act.ActivityState = target;
            act.WaitingForPreviousActivity = false;
            closed++;
        }

        if (closed > 0)
        {
            db.SaveChangesWithoutEventPropagation();
            App.Log.Info($"DealHygiene: closed {closed} open sales activity(ies) on deal '{deal.Name}' ({deal.DealStage?.Code}).");
        }

        return closed;
    }
}

public static class DealLossGate
{

    public static bool MayLose(AppDatabase db, IBusinessContext ctx, Deal deal)
    {
        if (deal == null || TenantContext.IsTechnical(ctx))
            return true;
        if (deal.LossReason != null && deal.LossReason != DealLossReason.NONE)
            return true;
        return !string.IsNullOrWhiteSpace(deal.ReasonForLossOrWin);
    }

    public static string CategoryOf(Deal deal)
    {
        if (deal == null)
            return "";
        if (deal.LossReason != null && deal.LossReason != DealLossReason.NONE)
            return deal.LossReason.Name ?? deal.LossReason.Code ?? "";
        return SalesResults.LossCategory(deal.ReasonForLossOrWin);
    }
}

public static class DealZombie
{
    public const int SilentDaysThreshold = 14;

    public static bool IsZombie(bool isOpen, bool paused, bool hasFutureOpenActivity, DateTime? lastInteractionAt, DateTime now)
    {
        if (!isOpen || paused)
            return false;
        if (!hasFutureOpenActivity)
            return true;
        if (lastInteractionAt.HasValue && (now - lastInteractionAt.Value).TotalDays > SilentDaysThreshold)
            return true;
        return false;
    }

    public static Activity BreakUpAndCloseLost(AppDatabase db, Deal deal, AppUser actor)
    {
        if (db == null || deal == null)
            throw new BusinessException("Deal not found.");

        var owner = actor ?? deal.Owner;
        var contact = deal.Contact ?? deal.Contacts?.FirstOrDefault();
        var toEmail = (contact?.Email ?? "").Trim();
        bool isCzech;
        using (Texts.For(deal.Tenant))
            isCzech = !string.Equals(System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, "en", StringComparison.OrdinalIgnoreCase);

        Activity emailDraft = null;
        if (!string.IsNullOrWhiteSpace(toEmail) && owner != null)
        {
            var contactName = (contact.Name ?? "").Trim();
            var productName = deal.Product?.Name ?? deal.Name ?? "";

            var subject = $"Closing the loop – {productName}";

            var greeting = (string.IsNullOrWhiteSpace(contactName) ? "Hello," : $"Hi {contactName},");

            var body = $"<p>{greeting}</p><p>I haven't heard back regarding {System.Net.WebUtility.HtmlEncode(productName)}, so I assume this isn't a priority right now.</p><p>I'll close our file for now so I don't clutter your inbox. If this comes back on your radar later, just reply to this e-mail and I'll be glad to reconnect.</p><p>Best regards,</p>";

            emailDraft = db.ActivitySet.Add(new Activity
            {
                Name = isCzech ? $"Break-up e-mail – {deal.Name}" : $"Break-up e-mail – {deal.Name}",
                Type = ActivityType.OutgoingEmail,
                ActivityState = ActivityState.NEW,
                Deal = deal,
                Contact = contact,
                AssignedTo = owner,
                PlannedTo = DateTime.Now,
                EmailToEmail = toEmail,
                EmailSubject = subject,
                Description = body,
            });
        }

        deal.LossReason = DealLossReason.NO_SHOW;
        if (string.IsNullOrWhiteSpace(deal.ReasonForLossOrWin))
            deal.ReasonForLossOrWin = "[NO_SHOW] Customer went silent; closed after break-up e-mail.";

        if (deal.DealStage != DealStage._9LOST)
        {
            var prev = deal.DealStage;
            deal.DealStage = DealStage._9LOST;
            db.DealStageLogSet.Add(new DealStageLog
            {
                Deal = deal,
                Name = deal.Name,
                FromStage = prev,
                ToStage = DealStage._9LOST,
            });
        }

        db.SaveChanges();
        DealHygiene.CloseOpenSalesActivities(db, deal, exceptActivityId: emailDraft?.Id);
        return emailDraft;
    }
}
