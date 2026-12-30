namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public static class ActivityIntake
{
    public static void OnCreated(AppDatabase db, Activity activity)
    {
        App.Log.Info($"New activity created {activity.Name}");

        var bornAi = activity.ActivityState == ActivityState.AI;

        TenantStamp.Align(db, activity);

        var activityTenant = activity.Tenant ?? activity.Deal?.Tenant;
        using var tenantScope = activityTenant != null ? TenantRun.Enter(activityTenant) : null;

        ConfigStampUtils.StampCreated(db, activity);

        ProductFamilyUtils.SeedFromDeal(db, activity);

        var inherited = RecordTeam.InheritFromDeal(activity);
        if (inherited > 0)
            App.Log.Debug($"OnNewActivity: '{activity.Name}' inherited {inherited} team member(s) from the deal.");

        LinkToDeal(activity);

        if (activity.Deal != null && activity.Deal.PriceTier == null && activity.PriceTier != null
            && ActivityOutcomes.CarriesLiveQualification(activity))
        {
            try
            {
                ProductFamilyUtils.ApplyQualificationToDeal(db, activity, activity.Deal);

                db.SaveChangesWithoutEventPropagation();
            }
            catch (Exception ex)
            {
                App.Log.Warning($"OnNewActivity: '{activity.Name}' - the price tier could not be applied to deal "
                    + $"'{activity.Deal.Name}' before the step ({ex.Message}); the step fills without it.");
            }
        }

        var handledByStep = EngineQueue.EnqueueStepIfEngine(db, activity);

        var da = activity?.DefaultActivity;

        if (!handledByStep)
        {
            var contact = activity.Contact ?? activity.Deal?.Contact;
            var hasTemplateBody = da != null && !string.IsNullOrWhiteSpace(da.Description);

            if (activity.Type == ActivityType.OutgoingEmail || activity.Type == ActivityType.IncomingEmail)
                PrepareEmailBody(db, activity, da, contact);
            else if (hasTemplateBody)
                PrepareDescriptionAndQueueAi(db, activity, da, contact);
            else
                App.Log.Debug($"OnNewActivity: '{activity.Name}' has no template body to render "
                    + $"({(da == null ? "no DefaultActivity" : "the template's Description is empty")}).");
        }

        if (!bornAi)
            RunBirthSideEffects(db, activity, allowAutoSend: !handledByStep);
        else
            ReleaseIfNothingQueued(db, activity);
    }

    internal static Action<Activity> BirthSideEffectsObserver = null;

    internal static void RunBirthSideEffects(AppDatabase db, Activity activity, bool allowAutoSend)
    {
        BirthSideEffectsObserver?.Invoke(activity);

        if (allowAutoSend)
            EmailUtils.TryAutoSend(db, activity);

        var assignee = ActivityUtils.SafeAssignedTo(activity);
        NotifyAssigned(db, activity, assignee);
        AutoPushToCalendar(db, activity, assignee);
        PrepareInvitation(db, activity, assignee);
    }

    private static void ReleaseIfNothingQueued(AppDatabase db, Activity activity)
    {
        try
        {
            if (activity.ActivityState != ActivityState.AI || activity.WaitingForPreviousActivity)
                return;
            if (EngineQueue.NewestRunOf(db, activity) != null || EngineQueue.DescribeOpenRun(db, activity) != null)
                return;
            AiOwnership.Release(db, activity, "nothing for the AI to do at birth");
        }
        catch (Exception ex)
        {
            App.Log.Warning($"OnNewActivity: '{activity.Name}' - the empty AI birth could not be handed over ({ex.Message}); the sweep will.");
        }
    }

    public static void OnChanged(AppDatabase db, Activity activity, Jetveo.Runtime.Api.Data.BusinessUser user)
    {

        TenantStamp.Align(db, activity);

        if (CallPlanner.ForgetAutoScheduleOnManualMove(activity, user))
            db.SaveChangesWithoutEventPropagation();

        PushCalendarChange(db, activity, user);

        if (activity.Deal != null)
        {
            LinkToDeal(activity);

            EmailUtils.MaterializeIncomingMailAttachments(db, activity);
        }

        EngineQueue.WakeDependents(db, activity);
    }

    public static void OnQualificationChanged(AppDatabase db, Activity activity)
    {
        if (db == null || activity?.Deal == null)
            return;

        if (!ActivityOutcomes.CarriesLiveQualification(activity))
            return;

        ProductFamilyUtils.ApplyQualificationToDeal(db, activity, activity.Deal);

        db.SaveChangesWithoutEventPropagation();
    }

    private static void PushCalendarChange(AppDatabase db, Activity activity,
        Jetveo.Runtime.Api.Data.BusinessUser user)
    {
        if (!TenantConfig.MicrosoftOf(TenantConfig.TenantIdOf(activity)).CalendarAutoPush
            || string.IsNullOrWhiteSpace(activity.MeetingExternalEventId))
            return;

        if (CalendarSync.ComputeStamp(activity) != activity.MeetingSyncStamp || RecordTeam.Of(activity).Count > 0)
            EngineQueue.ScheduleCommand(db, EngineQueue.CmdCalendarPush, EngineQueue.CalendarPayload(allowCreate: false),
                DateTime.Now, activity);

        if (user != App.Security.TechnicalUsers.System)
        {
            activity.ChangedAt = DateTime.Now;
            activity.ChangedBy = user;
        }
    }

    internal static string RecipientEmail(Activity a)
        => (a?.Contact ?? a?.Deal?.Contact)?.Email ?? "";

    private static void LinkToDeal(Activity activity)
    {
        if (activity.Deal == null)
            return;

        activity.Deal.Activities ??= new List<Activity>();
        if (!activity.Deal.Activities.Any(a => a == activity))
            activity.Deal.Activities.Add(activity);
    }

    internal static void PrepareEmailBody(AppDatabase db, Activity activity, DefaultActivity da,
        Contact contact, bool allowAi = true)
    {
        var templateBody = da?.Description;
        var hasTemplate = !string.IsNullOrWhiteSpace(templateBody);

        string Normalize(string s) => System.Text.RegularExpressions.Regex.Replace(s ?? "", @"\s+", " ").Trim();
        var currentBody = Normalize(activity.Description);

        bool userWroteBody = currentBody.Length > 0
            && (!hasTemplate || !string.Equals(currentBody, Normalize(templateBody), System.StringComparison.Ordinal));

        bool hasPrompt = PromptLookup.Live(da?.InputPrompt) != null;

        if (!userWroteBody && hasTemplate)
            DocumentFlow.AdoptDealDocument(db, activity, templateBody);

        if (!userWroteBody && hasTemplate && DocumentFlow.WaitsForDocument(db, activity, templateBody))
        {
            activity.Description = templateBody;
            activity.WaitingForPreviousActivity = true;
            if (string.IsNullOrEmpty(activity.EmailToEmail))
                activity.EmailToEmail = RecipientEmail(activity);
            App.Log.Info($"OnNewActivity: '{activity.Name}' waits for its document "
                + "- the body is prepared once the document is confirmed.");
            return;
        }

        if (userWroteBody && !hasPrompt)
        {
            App.Log.Debug($"OnNewActivity: '{activity.Name}' — the e-mail body was written by the sales rep, neither the template nor AI will be used.");
        }
        else
        {
            if (!userWroteBody && hasTemplate)
            {

                var document = DocumentFlow.DocumentOf(db, activity);
                var rendered = DocumentFlow.FillDocumentPlaceholders(templateBody, activity.Deal, contact, document?.DocumentNumber, document);

                rendered = EmailText.KeepDocumentLink(rendered, t => TemplateService.Render(t, activity, contact, activity.Deal));

                activity.Description = rendered;
            }
            else if (userWroteBody)
            {
                App.Log.Debug($"OnNewActivity: '{activity.Name}' — the e-mail body was edited by the sales rep; the template has an InputPrompt, so the edited body is the prompt's input.");
            }

            if (hasPrompt && allowAi)
            {
                App.Log.Debug($"Email activity '{activity.Name}' has an InputPrompt — personalizing it from the previous call");
                ScriptPersonalization.AiEnrichActivityDescription(db, activity);
            }
        }

        if (activity.Type == ActivityType.OutgoingEmail)
            AppendSignature(db, activity);

        var generated = !userWroteBody || !string.IsNullOrWhiteSpace(ActivityEvidence.GetDescriptionBaseline(activity));
        if (generated && !string.IsNullOrWhiteSpace(activity.Description))
            ActivityEvidence.SetDescriptionBaseline(activity, activity.Description);

        if (string.IsNullOrEmpty(activity.EmailToEmail))
            activity.EmailToEmail = RecipientEmail(activity);

        if (string.IsNullOrEmpty(activity.EmailSubject) && da != null)
            activity.EmailSubject = EmailUtils.RenderSubjectForActivity(db, activity, da.EmailSubject, contact);
    }

    private static void AppendSignature(AppDatabase db, Activity activity)
    {
        var signature = SignatureFor(db, activity);
        var signed = EmailText.WithSignature(activity.Description, signature);
        if (signed != (activity.Description ?? ""))
            activity.Description = signed;
    }

    internal static string SignatureFor(AppDatabase db, Activity activity)
    {
        if (activity == null || activity.Type != ActivityType.OutgoingEmail)
            return "";

        MailAccount sender = null;
        try
        {
            sender = MailboxUtils.SenderFor(db, activity, out _);
            if (activity.Mailbox == null && sender?.Mailbox != null)
                activity.Mailbox = sender.Mailbox;
        }
        catch (System.Exception ex)
        {
            App.Log.Warning($"OnNewActivity: '{activity.Name}' - the sending mailbox could not be chosen ({ex.Message}); the user's signature is used.");
        }

        return !string.IsNullOrWhiteSpace(sender?.Signature)
            ? sender.Signature
            : ActivityUtils.SafeAssignedTo(activity)?.EmailSignature ?? "";
    }

    private static void PrepareDescriptionAndQueueAi(AppDatabase db, Activity activity, DefaultActivity da,
        Contact contact)
    {
        activity.Description = ScriptPersonalization.RenderPlainDescription(activity, da.Description, contact);

        ActivityEvidence.SetDescriptionBaseline(activity, activity.Description);

        var operation = PromptLookup.Live(da.InputPrompt) == null ? null : EngineQueue.DescribeOperationFor(activity);

        if (operation == null)
        {
            App.Log.Debug($"NO AI {activity.Name}");
            return;
        }

        EngineQueue.EnqueueDescribe(db, activity, operation);
        App.Log.Debug($"AI {operation} of '{activity.Name}' queued");
    }

    private static void NotifyAssigned(AppDatabase db, Activity activity, AppUser assignee)
    {
        if (assignee == null)
        {
            App.Log.Debug($"OnNewActivity: '{activity.Name}' has no assigned user — the assignment notification is skipped.");
            return;
        }

        var da = activity?.DefaultActivity;
        var selfClosingStep = !StepRunner.IsPlainActivity(da) && (da.AutoComplete
            || da.StepOperation == StepOperation.AI_ASSESSMENT
            || da.StepOperation == StepOperation.AI_COMMITMENTS
            || da.StepOperation == StepOperation.PROPAGATE_DEAL_DESCRIPTION
            || da.StepOperation == StepOperation.DOCUMENT_FILL);

        var workedInMakej = ErpProjects.SendsAfterBrief(da);

        if (selfClosingStep || workedInMakej || activity.UserCreated == assignee.Account || !assignee.NotifyNewAssignedActivity)
            return;

        var tenant = activity.Tenant ?? activity.Deal?.Tenant;
        using var language = Texts.For(tenant);

        using var run = tenant != null ? TenantRun.Enter(tenant) : null;
        var emailTemplate = new TemplateObject.MainNotifyModel
        {
            Title = App.Translations.Notify.NewActivityTitle,
            Message = App.Translations.Notify.NewActivityMessage,
            Content = AppTemplates.Notify.NewActivity.Render(activity),
            Link = $"{App.Urls.Pages.Activity_detail.Generate(activity)}"
        };

        try
        {

            MailQueueUtils.EnqueueNotification(
                db,
                assignee.Email,
                Texts.Format(App.Translations.Notify.NewActivitySubject, activity.Name),
                AppTemplates.Notify.Main.Render(emailTemplate)
            );
        }
        catch (Exception ex)
        {
            App.Log.Error($"OnNewActivity: the assignment notification for '{activity.Name}' could not be queued", ex);
        }
    }

    private static void AutoPushToCalendar(AppDatabase db, Activity activity, AppUser assignee)
    {

        if (activity.Type == ActivityType.Meeting && activity.Source == ActivitySource.Assistant)
            return;

        QueueCalendarPush(db, activity, assignee);
    }

    internal static void PrepareInvitation(AppDatabase db, Activity activity, AppUser assignee)
    {
        if (!WantsInvitation(activity) || !CalendarSync.IsCalendarUser(assignee)
            || TenantConfig.MicrosoftOf(TenantConfig.TenantIdOf(activity)).CalendarAutoPush
            || PromptLookup.Resolve(db, DefaultPromptFor.CALENDAR_INVITE, activity.Product ?? activity.Deal?.Product) == null)
            return;
        SmartActivityEngine.EnsureMeetingInvitationDrafted(db, activity);
    }

    internal static bool WantsInvitation(Activity activity) =>
        activity != null && activity.Type == ActivityType.Meeting
        && (activity.Source == ActivitySource.Manual
            || (activity.Source != ActivitySource.Assistant && activity.Source != ActivitySource.Outlook
                && activity.DefaultActivity != null && !NextMeetingDate.PlanIsStillAutomatic(activity)))
        && activity.PlannedTo.HasValue && activity.PlannedTo.Value > DateTime.Now
        && string.IsNullOrWhiteSpace(activity.MeetingCalendarId) && string.IsNullOrWhiteSpace(activity.MeetingExternalEventId)
        && CalendarInvite.CustomerAttendees(activity).Count > 0;

    internal static void QueueCalendarPush(AppDatabase db, Activity activity, AppUser assignee)
    {
        if (!TenantConfig.MicrosoftOf(TenantConfig.TenantIdOf(activity)).CalendarAutoPush
            || (activity.Type != ActivityType.Meeting && activity.Type != ActivityType.PhoneCall)
            || !(activity.PlannedTo.HasValue && activity.PlannedTo.Value > DateTime.Now)
            || !string.IsNullOrWhiteSpace(activity.MeetingCalendarId)
            || !string.IsNullOrWhiteSpace(activity.MeetingExternalEventId)
            || !CalendarSync.IsCalendarUser(assignee))
            return;

        EngineQueue.ScheduleCommand(db, EngineQueue.CmdCalendarPush, EngineQueue.CalendarPayload(allowCreate: true),
            DateTime.Now, activity);
        App.Log.Info($"OnNewActivity: calendar auto-push for '{activity.Name}' queued.");
    }
}
