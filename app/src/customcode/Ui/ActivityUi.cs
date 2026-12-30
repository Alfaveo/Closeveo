namespace Closeveo;

public static class ActivityUi
{
    internal static string Join(params string[] parts)
        => string.Join(" · ", parts.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()));

    internal static string PersonName(Contact contact)
        => contact == null ? "" : ((contact.Name ?? "") + " " + (contact.Surname ?? "")).Trim();

    internal static string When(DateTime value)
    {
        var time = value.ToShortTimeString();
        if (value.Date == DateTime.Today)
            return Texts.Format(App.Translations.ActivityUi.TodayAt, time);
        if (value.Date == DateTime.Today.AddDays(1))
            return Texts.Format(App.Translations.ActivityUi.TomorrowAt, time);
        return value.ToShortDateString() + " " + time;
    }

    internal static bool IsOverdue(Activity activity)
        => activity != null && activity.ActivityState == ActivityState.NEW
           && activity.PlannedTo.HasValue && activity.PlannedTo.Value < DateTime.Now;

    internal static string Term(Activity activity)
    {
        if (activity?.PlannedTo == null)
            return "";
        var term = When(activity.PlannedTo.Value);
        if (!IsOverdue(activity))
            return term;
        var days = (DateTime.Today - activity.PlannedTo.Value.Date).Days;
        return term + " (" + (days > 0
            ? Texts.Format(App.Translations.ActivityUi.OverdueDays, days)
            : App.Translations.ActivityUi.Overdue) + ")";
    }

    public static string HeaderSubtitle(Activity activity)
    {
        if (activity == null) return "";
        var contact = activity.Contact ?? activity.Deal?.Contact;
        var person = contact == null ? ""
            : PersonName(contact) + (string.IsNullOrWhiteSpace(contact.Phone) ? "" : " (" + contact.Phone + ")");
        return Join(activity.Type?.Name, activity.ActivityState?.Name, Term(activity),
            activity.AssignedTo?.Name, activity.Deal?.Name, person);
    }

    public static string EmailLine(Activity activity)
    {
        if (activity == null) return "";
        var from = !string.IsNullOrWhiteSpace(activity.EmailFromEmail) ? activity.EmailFromEmail : activity.Mailbox?.Email;
        return Join(
            string.IsNullOrWhiteSpace(from) ? "" : Texts.Format(App.Translations.ActivityUi.EmailFrom, from),
            string.IsNullOrWhiteSpace(activity.EmailToEmail) ? "" : Texts.Format(App.Translations.ActivityUi.EmailTo, activity.EmailToEmail),
            string.IsNullOrWhiteSpace(activity.EmailCcEmails) ? "" : Texts.Format(App.Translations.ActivityUi.EmailCc, activity.EmailCcEmails));
    }

    public static string EmailTitle(Activity activity)
        => string.IsNullOrWhiteSpace(activity?.EmailSubject) ? App.Translations.ActivityUi.Email : activity.EmailSubject;

    public static string DeleteQuestion(Activity activity)
        => Texts.Format(App.Translations.ActivityUi.DeleteActivityQuestion, activity?.Name ?? "");

    public static string MetricSubtitle(ActivityMetric metric)
        => metric == null ? "" : Join(metric.Code, metric.Source,
            metric.CapturedAt.HasValue ? metric.CapturedAt.Value.ToShortDateString() + " " + metric.CapturedAt.Value.ToShortTimeString() : "",
            metric.Activity?.Name);

    public static string NewActivityContext(Deal deal, Contact contact, Activity previous)
    {
        var parts = new List<string>();
        if (deal != null) parts.Add(Texts.Format(App.Translations.ActivityUi.ForDeal, deal.Name));
        if (contact != null) parts.Add(Texts.Format(App.Translations.ActivityUi.ForContact, PersonName(contact)));
        if (previous != null) parts.Add(Texts.Format(App.Translations.ActivityUi.AfterActivity, previous.Name));
        return Join(parts.ToArray());
    }

    public static string MyDaySubtitle(AppDatabase db, IBusinessContext ctx)
    {
        var today = DateTime.Today;
        var tomorrow = today.AddDays(1);
        var now = DateTime.Now;
        var mine = Scope.MyActivities(db.ActivitySet, db, ctx)
            .Where(a => a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI);
        var dueToday = mine.Count(a => a.PlannedTo.HasValue && a.PlannedTo.Value >= today && a.PlannedTo.Value < tomorrow);
        var overdue = mine.Count(a => a.ActivityState == ActivityState.NEW && a.PlannedTo.HasValue && a.PlannedTo.Value < now);
        var drafts = MenuBadges.DealsWithDraft(db);
        var idleDeals = Scope.MyDeals(db.DealSet, db, ctx).Count(x => x.DealStage != DealStage._0NONE && x.DealStage != DealStage._9LOST
            && x.DealStage != DealStage._7WON && x.DealStage != DealStage._8MERGED && x.Owner.Account == ctx.User
            && !x.Activities.Any(a => (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI)
                && (a.StepVisibility == null || a.StepVisibility != StepVisibility.SYSTEM))
            && !drafts.Contains(x.Id));
        return Join(
            Texts.Format(App.Translations.ActivityUi.CountToday, dueToday),
            overdue == 0 ? "" : Texts.Format(App.Translations.ActivityUi.CountOverdue, overdue),
            idleDeals == 0 ? "" : Texts.Format(App.Translations.ActivityUi.CountIdleDeals, idleDeals));
    }
}

public static class StepUi
{

    public static string HeaderSubtitle(DefaultActivity step)
    {
        if (step == null) return "";
        var operation = step.StepOperation == null || step.StepOperation == StepOperation.NONE ? "" : step.StepOperation.Name;
        return ActivityUi.Join(step.Type?.Name, step.Product?.Name, operation,
            step.Archived ? App.Translations.ActivityUi.Archived : "");
    }

    public static string DeleteQuestion(DefaultActivity step)
        => Texts.Format(App.Translations.ActivityUi.DeleteStepQuestion, step?.Name ?? "");

    public static string CreateSubtitle(DefaultActivity step)
        => step?.Product == null ? "" : Texts.Format(App.Translations.ActivityUi.ForProduct, step.Product.Name);

    public static string RuleTitle(ActivityRules rule)
    {
        if (rule == null) return "";
        var from = rule.DefaultActivity?.Name ?? App.Translations.ActivityUi.Rule;
        return rule.ActivityState == null ? from : from + " → " + rule.ActivityState.Name;
    }

    public static string RuleSubtitle(ActivityRules rule)
        => rule?.DefaultActivity == null ? "" : ActivityUi.Join(rule.DefaultActivity.Type?.Name, rule.DefaultActivity.Product?.Name);
}

public static class MailUi
{

    public static string MailboxSubtitle(Mailbox mailbox)
    {
        if (mailbox == null) return "";
        var title = string.IsNullOrWhiteSpace(mailbox.Name) ? "" : mailbox.Email;
        return ActivityUi.Join(title, mailbox.EmailProvider?.Name,
            mailbox.Owner == null ? "" : Texts.Format(App.Translations.ActivityUi.OwnerIs, mailbox.Owner.Name),
            MailboxStatus.SendsLine(mailbox), MailboxStatus.ReadsLine(mailbox),
            mailbox.Archived ? App.Translations.ActivityUi.Archived : "");
    }

    public static string MailboxTitle(Mailbox mailbox)
        => mailbox == null ? "" : !string.IsNullOrWhiteSpace(mailbox.Name) ? mailbox.Name : mailbox.Email ?? "";

    public static string MailboxCreateSubtitle(Mailbox mailbox)
        => mailbox?.Owner == null ? "" : Texts.Format(App.Translations.ActivityUi.ForUser, mailbox.Owner.Name);

    public static string QueueSubtitle(MailQueue item)
    {
        if (item == null) return "";
        string when;
        if (item.SentAt.HasValue)
            when = Texts.Format(App.Translations.ActivityUi.SentAt, ActivityUi.When(item.SentAt.Value));
        else if (item.ScheduledFor != default)
            when = Texts.Format(App.Translations.ActivityUi.ScheduledFor, ActivityUi.When(item.ScheduledFor));
        else
            when = "";
        return ActivityUi.Join(item.MailQueueState?.Name,
            string.IsNullOrWhiteSpace(item.Recipient) ? "" : Texts.Format(App.Translations.ActivityUi.EmailTo, item.Recipient),
            when,
            item.Attempts > 0 ? Texts.Format(App.Translations.ActivityUi.Attempt, item.Attempts) : "");
    }

    public static string QueueTitle(MailQueue item)
        => item == null ? "" : !string.IsNullOrWhiteSpace(item.Subject) ? item.Subject : item.Name ?? "";
}

public static class EngineUi
{

    public static string RunSubtitle(EngineRun run)
    {
        if (run == null) return "";
        long? duration = run.DurationMs;
        long? input = run.InputTokens;
        long? output = run.OutputTokens;
        long? attempts = run.Attempts;
        var seconds = duration.HasValue && duration.Value > 0
            ? (duration.Value / 1000.0).ToString("0.0", System.Globalization.CultureInfo.CurrentCulture) + " s"
            : "";
        var tokens = (input ?? 0) > 0 || (output ?? 0) > 0
            ? Texts.Format(App.Translations.ActivityUi.Tokens, input ?? 0, output ?? 0)
            : "";
        return ActivityUi.Join(run.Kind, run.State, run.Model, seconds, tokens,
            (attempts ?? 0) > 1 ? Texts.Format(App.Translations.ActivityUi.Attempt, attempts) : "");
    }
}
