namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public static class ActivityOutcomes
{
    public static void CreateResultActivities(AppDatabase db, Activity activity)
    {

        if (activity.ActivityState == ActivityState.NEXT
            && !ProductFamilyUtils.TryValidateNext(db, activity, out var qualificationError))
        {
            activity.ErrorMessage = qualificationError;
            App.Log.Warning($"CreateResultActivities: {qualificationError} Activity '{activity.Name}' (id={activity.Id}) was not converted.");

            if (activity.CanChangeState(ActivityState.NEW))
                activity.ActivityState = ActivityState.NEW;

            db.SaveChangesWithoutEventPropagation();
            return;
        }

        var defaultActivity = activity.DefaultActivity;

        if (defaultActivity == null)
        {

            if (ShouldDiscardInquiry(activity, activity.Deal))
                DiscardInquiryNow(db, activity.Deal, activity);

            CreateImplicitOnly(db, activity);
            return;
        }

        var rule = defaultActivity.ActivityRules?.FirstOrDefault(a => a.ActivityState == activity.ActivityState);

        var explicitNext = ProductFamilyUtils.ExplicitNextActivity(activity);

        if (explicitNext != null && explicitNext.Archived)
        {
            App.Log.Warning($"CreateResultActivities: '{activity.Name}' was to continue with '{explicitNext.Name}', which is "
                + "ARCHIVED - not created; the rule's follow-ups apply instead.");
            explicitNext = null;
        }

        if (rule == null && explicitNext == null && !StepRunner.AnyImplicitCandidate(db, activity))
        {
            if (ShouldDiscardInquiry(activity, activity.Deal))
                DiscardInquiryNow(db, activity.Deal, activity);
            return;
        }

        var deal = activity.Deal;
        ApplyQualification(db, activity, deal);
        var wasWon = deal?.DealStage == DealStage._7WON;
        var wasLost = deal?.DealStage == DealStage._9LOST;

        if (DealSteps.IsStepOfAnotherProduct(activity, deal))
        {
            if (rule != null && rule.MoveToNextStage != null && rule.MoveToNextStage != DealStage._0NONE)
                App.Log.Info($"CreateResultActivities: '{activity.Name}' is a step of '{activity.Product?.Name}', another product "
                    + $"of deal '{deal?.Name}': its rule's stage '{rule.MoveToNextStage.Code}' does not move the deal, which "
                    + $"stays in '{deal?.DealStage?.Code ?? "-"}'.");
        }
        else
        {
            var targetStage = TargetStageFor(deal, activity, rule);

            if (targetStage != null && DealQualification.Qualifies(targetStage.Code))
            {
                try { ApplyActivityCompanyToInquiry(db, deal, activity); }
                catch (Exception ex) { App.Log.Error($"CreateResultActivities: company from activity '{activity?.Name}' could not be applied to deal '{deal?.Name}'", ex); }
            }
            MoveDealStage(deal, targetStage, activity);
        }

        var nextActivities = SelectFollowUps(db, activity, defaultActivity, rule, explicitNext);
        CreateFollowUps(db, activity, defaultActivity, deal, nextActivities, isExplicitManualChoice: explicitNext != null);

        db.SaveChanges();

        var ruleDocuments = CreateRuleDocuments(db, activity, defaultActivity, rule, deal, explicitNext, nextActivities.Count);

        if (deal != null && ((!wasWon && deal.DealStage == DealStage._7WON) || (!wasLost && deal.DealStage == DealStage._9LOST)))
            DealHygiene.CloseOpenSalesActivities(db, deal, exceptActivityId: activity.Id,
                exceptDocumentIds: ruleDocuments.Select(d => d.Id).ToList());

        if (!wasWon && deal?.DealStage == DealStage._7WON)
            FlowErpExporter.OnDealWon(db, deal);

        var newCalls = db.ActivitySet
            .Where(a => a.PreviousActivity == activity
                && (a.Type == ActivityType.PhoneCall || a.Type == ActivityType.Meeting))
            .ToList();
        RetireAttemptBehind(db, activity, newCalls);

        if (activity.ActivityState == ActivityState.NORESPONSE && newCalls.Any(c => c.Type == activity.Type))
        {
            App.Log.Info($"CreateResultActivities: '{activity.Name}' stays No response - the next attempt "
                + $"'{newCalls.First(c => c.Type == activity.Type).Name}' takes over.");
        }
        else if (activity.ActivityState == ActivityState.NORESPONSE)
        {
            if (activity.CanChangeState(ActivityState.NEW))
            {
                activity.ActivityState = ActivityState.NEW;
                db.SaveChangesWithoutEventPropagation();
            }
            else
            {
                App.Log.Warning($"CreateResultActivities: activity '{activity.Name}' (id={activity.Id}) cannot move from NORESPONSE back to NEW, leaving as is");
            }
        }
    }

    private static void CreateImplicitOnly(AppDatabase db, Activity activity)
    {
        if (!StepRunner.AnyImplicitCandidate(db, activity))
        {
            App.Log.Debug($"CreateResultActivities: activity '{activity.Name}' (id={activity.Id}) has no DefaultActivity and no implicit step, nothing to create");
            return;
        }

        var steps = SelectFollowUps(db, activity, null, null, null);
        if (steps.Count == 0)
            return;

        CreateFollowUps(db, activity, null, activity.Deal, steps);
        db.SaveChanges();
    }

    private static void RetireAttemptBehind(AppDatabase db, Activity activity, List<Activity> newCalls)
    {
        var waiting = activity.PreviousActivity;
        if (waiting == null)
            return;
        if (waiting.ActivityState != ActivityState.NEW || waiting.PreviousActivityState != ActivityState.NORESPONSE)
            return;

        var successor = newCalls.FirstOrDefault(c => c.Type == waiting.Type);
        var funnelEnd = LossWinReason.RuleDecision(activity);
        if (successor == null && funnelEnd == null)
            return;
        var why = successor != null
            ? $"'{successor.Name}' is the next attempt"
            : $"'{activity.Name}' ends the funnel ({funnelEnd.Code})";

        if (!waiting.CanChangeState(ActivityState.NORESPONSE))
        {
            App.Log.Warning($"CreateResultActivities: '{waiting.Name}' cannot return to No response although {why}; it stays open.");
            return;
        }

        waiting.ActivityState = ActivityState.NORESPONSE;
        db.SaveChangesWithoutEventPropagation();
        App.Log.Info($"CreateResultActivities: '{waiting.Name}' back to No response - {why}.");
    }

    private static void ApplyQualification(AppDatabase db, Activity activity, Deal deal)
    {

        ProductFamilyUtils.ApplyQualificationToDeal(db, activity, deal,
            allowFamilySwitch: activity.ActivityState == ActivityState.NEXT);

        try { InquiryIdentityUtils.EnsureDealIdentity(db, deal, activity); }
        catch (Exception ex) { App.Log.Error($"CreateResultActivities: contact/company of deal '{deal?.Name}' could not be completed", ex); }
    }

    private static bool ShouldDiscardInquiry(Activity activity, Deal deal)
        => activity != null
            && DealQualification.IsInquiry(deal)
            && activity.ActivityState == ActivityState.LOST
            && !DealSteps.IsStepOfAnotherProduct(activity, deal);

    private static void DiscardInquiryNow(AppDatabase db, Deal deal, Activity activity)
    {
        var wasLost = deal.DealStage == DealStage._9LOST;
        MoveDealStage(deal, DealStage._9LOST, activity);
        db.SaveChanges();
        if (!wasLost && deal.DealStage == DealStage._9LOST)
            DealHygiene.CloseOpenSalesActivities(db, deal, exceptActivityId: activity?.Id);
    }

    internal static DealStage TargetStageFor(Deal deal, Activity activity, ActivityRules rule)
    {
        if (deal == null || activity == null)
            return rule?.MoveToNextStage;

        if (DealQualification.IsInquiry(deal) && activity.ActivityState == ActivityState.LOST)
            return DealStage._9LOST;

        return rule?.MoveToNextStage;
    }

    internal static DealLossReason DefaultLossReasonFor(Activity activity)
    {
        if (activity != null)
        {
            if (activity.ActivityState == ActivityState.NORESPONSE
                || activity.PreviousActivity?.ActivityState == ActivityState.NORESPONSE
                || activity.PreviousActivity?.PreviousActivityState == ActivityState.NORESPONSE
                || SmartActivityEngine.IsStaleRetryActivityName(activity.Name, includeAutoDocFollowUp: false))
                return DealLossReason.NO_SHOW;
        }
        return DealLossReason.OUT_OF_ICP;
    }

    internal static bool EnsureLossReasonForOutcome(Deal deal, Activity source)
    {
        if (deal == null)
            return false;
        if ((deal.LossReason != null && deal.LossReason != DealLossReason.NONE)
            || !string.IsNullOrWhiteSpace(deal.ReasonForLossOrWin))
            return false;

        deal.LossReason = DefaultLossReasonFor(source);
        return true;
    }

    private static void ApplyActivityCompanyToInquiry(AppDatabase db, Deal deal, Activity activity)
    {
        if (db == null || deal == null || activity == null || !DealQualification.IsInquiry(deal))
            return;
        if (deal.Company != null && !deal.Company.Placeholder)
            return;

        var tenant = deal.Tenant ?? activity.Tenant ?? TenantMatch.TenantOf(db);
        if (tenant == null)
            return;

        var contactSameTenant = deal.Contact != null && DealQualification.SameTenant(tenant, deal.Contact.Tenant);

        if (activity.Company != null && !activity.Company.Placeholder && DealQualification.SameTenant(tenant, activity.Company.Tenant))
        {
            deal.Company = activity.Company;
            if (contactSameTenant && (deal.Contact.Company == null || deal.Contact.Company.Placeholder))
                deal.Contact.Company = activity.Company;
            db.SaveChanges();
            return;
        }

        var typed = ActivityUtils.NewCompanyOf(activity);
        if (string.IsNullOrWhiteSpace(typed))
            return;

        using var run = TenantRun.Enter(tenant);
        var company = InquiryIdentityUtils.FindCompany(db, "", typed);
        if (company == null || company.Placeholder)
        {
            company = db.CompanySet.Add(new Company
            {
                Name = typed,
                Placeholder = false,
                Tenant = tenant,
            });
        }
        deal.Company = company;
        if (contactSameTenant && (deal.Contact.Company == null || deal.Contact.Company.Placeholder))
            deal.Contact.Company = company;
        db.SaveChanges();
    }

    internal static void MoveDealStage(Deal deal, DealStage stage, Activity source = null)
    {
        if (deal == null || stage == null || stage == DealStage._0NONE)
            return;

        if (deal.DealStage == stage)
        {
            App.Log.Debug($"CreateResultActivities: deal '{deal.Name}' is already in stage '{stage.Code}', nothing to move.");
            return;
        }

        var previousLossReason = deal.LossReason;
        var setDefaultLossReason = stage == DealStage._9LOST && EnsureLossReasonForOutcome(deal, source);

        if (deal.CanChangeState(stage))
            deal.DealStage = stage;
        else
        {
            if (setDefaultLossReason)
                deal.LossReason = previousLossReason;

            App.Log.Warning($"CreateResultActivities: deal '{deal.Name}' cannot move from '{deal.DealStage?.Code ?? "-"}' to '{stage.Code}', keeping current stage. Add the transition in the designer or clear MoveToNextStage on this rule.");
        }
    }

    private static List<DefaultActivity> SelectFollowUps(AppDatabase db, Activity activity,
        DefaultActivity defaultActivity, ActivityRules rule, DefaultActivity explicitNext)
    {

        var selectedProduct = ProductFamilyUtils.SelectedProduct(activity);
        List<DefaultActivity> nextActivities;

        if (explicitNext != null && explicitNext.Archived)
        {
            App.Log.Warning($"CreateResultActivities: '{activity.Name}' was to continue with '{explicitNext.Name}', which is "
                + "ARCHIVED - not created; the rule's follow-ups apply instead.");
            explicitNext = null;
        }

        if (explicitNext != null)
        {

            nextActivities = new List<DefaultActivity> { explicitNext };
            App.Log.Info($"CreateResultActivities: '{activity.Name}' continues with the manually chosen activity '{explicitNext.Name}'"
                + $" (product '{selectedProduct?.Name ?? "-"}'), the rule's candidates do not apply.");
        }
        else if (rule == null)
        {

            nextActivities = new List<DefaultActivity>();
        }
        else
        {
            var archived = rule.NextActivities.Where(next => next != null && next.Archived).ToList();
            if (archived.Count > 0)
                App.Log.Warning($"CreateResultActivities: rule '{defaultActivity.Name}' [{activity.ActivityState?.Code ?? "-"}] lists "
                    + $"ARCHIVED follow-up(s) {string.Join(", ", archived.Select(a => $"'{a.Name}'"))} - not created. "
                    + "Remove them from the rule (StepConfigLint reports the same).");

            nextActivities = rule.NextActivities
                .Where(next => next != null && !next.Archived && !StepRunner.IsDocumentStep(next)
                    && ProductFamilyUtils.IsAllowedNextActivity(selectedProduct, next))
                .ToList();

            var dropped = rule.NextActivities
                .Where(next => next != null && !next.Archived && !StepRunner.IsDocumentStep(next)
                    && !ProductFamilyUtils.IsAllowedNextActivity(selectedProduct, next))
                .Select(next => $"'{next.Name}' ({next.Product?.Name ?? "-"})")
                .ToList();
            var ruleProduct = defaultActivity.Product?.Name ?? "-";
            if (dropped.Count > 0)
                App.Log.Debug($"CreateResultActivities: '{activity.Name}' state={activity.ActivityState?.Code ?? "-"} — {dropped.Count} follow-up(s) "
                    + $"of rule '{defaultActivity.Name}' (product '{ruleProduct}') dropped for '{selectedProduct?.Name ?? "-"}': {string.Join(", ", dropped)}.");

            if (nextActivities.Count == 0 && dropped.Count > 0)
            {
                var branchesBelow = rule.NextActivities.Any(n => n?.Product != null
                    && ProductFamilyUtils.IsStrictDescendant(selectedProduct, n.Product));
                var cause = selectedProduct == null || branchesBelow
                    ? $"the funnel is still on '{selectedProduct?.Name ?? "-"}' and every candidate is a product below it "
                      + "— the rep has to choose a Qualified Product"
                    : $"the deal is narrowed to '{selectedProduct.Name}' and every candidate belongs to another branch "
                      + $"— a leftover activity of '{ruleProduct}' on a re-narrowed deal, or a rule pointing at another "
                      + "branch (see StepConfigLint)";
                App.Log.Warning($"CreateResultActivities: rule '{defaultActivity.Name}' (product '{ruleProduct}') "
                    + $"[{activity.ActivityState?.Code ?? "-"}] has {rule.NextActivities.Count} follow-up(s) and none may be created "
                    + $"for activity '{activity.Name}' (id={activity.Id}) — dropped: {string.Join(", ", dropped)}; {cause}.");
            }
        }

        var implicitAt = 0;
        foreach (var step in StepRunner.ImplicitSteps(db, activity, selectedProduct))
        {
            if (nextActivities.Any(n => n.Id == step.Id))
                continue;

            bool alreadyCreated = db.ActivitySet.Any(a => a.PreviousActivity == activity
                && a.DefaultActivity == step
                && a.ActivityState != ActivityState.CANCEL);
            if (alreadyCreated)
                continue;

            nextActivities.Insert(implicitAt++, step);
            App.Log.Info($"CreateResultActivities: implicit step '{step.Name}' after '{activity.Name}' [{activity.ActivityState?.Code ?? "-"}].");
        }

        return nextActivities;
    }

    private static List<GeneratedDocument> CreateRuleDocuments(AppDatabase db, Activity activity, DefaultActivity defaultActivity,
        ActivityRules rule, Deal deal, DefaultActivity explicitNext, int followUps)
    {
        var added = new List<GeneratedDocument>();
        if (rule == null)
            return added;

        var selectedProduct = ProductFamilyUtils.SelectedProduct(activity);

        var candidates = (rule.NextTemplates ?? Enumerable.Empty<DocumentTemplate>())
            .Where(t => t != null)
            .Select(t => new { Template = t, Product = t.Product, Archived = t.Archived })
            .Concat((rule.NextActivities ?? Enumerable.Empty<DefaultActivity>())
                .Where(s => s != null && StepRunner.IsDocumentStep(s) && s.DocumentTemplate != null)
                .Select(s => new { Template = s.DocumentTemplate, Product = s.Product ?? s.DocumentTemplate.Product,
                    Archived = s.Archived || s.DocumentTemplate.Archived }))
            .ToList();
        if (candidates.Count == 0)
            return added;

        if (explicitNext != null)
        {
            App.Log.Info($"CreateResultActivities: '{activity.Name}' continues with the manually chosen activity, "
                + $"the {candidates.Count} document(s) of rule '{defaultActivity.Name}' are not created.");
            return added;
        }

        var created = 0;
        var dropped = new List<string>();
        var done = new HashSet<Guid>();
        foreach (var candidate in candidates)
        {
            var template = candidate.Template;
            if (!done.Add(template.Id))
                continue;
            if (candidate.Archived)
            {
                App.Log.Warning($"CreateResultActivities: rule '{defaultActivity.Name}' [{activity.ActivityState?.Code ?? "-"}] lists the "
                    + $"ARCHIVED document template '{template.Name}' - not created. Remove it from the rule.");
                continue;
            }

            var owner = deal?.Tenant ?? activity.Tenant;
            if (!DealQualification.SameTenant(template.Tenant, owner))
            {
                App.Log.Warning($"CreateResultActivities: rule '{defaultActivity.Name}' [{activity.ActivityState?.Code ?? "-"}] lists the "
                    + $"document template '{template.Name}' of another tenant - not created.");
                continue;
            }
            if (!ProductFamilyUtils.IsAllowedProduct(selectedProduct, candidate.Product))
            {
                dropped.Add($"'{template.Name}' ({candidate.Product?.Name ?? "-"})");
                continue;
            }

            var existing = (deal != null
                    ? db.GeneratedDocumentSet.Where(d => d.Deal == deal && d.DocumentTemplate == template && d.DocumentStatus != DocumentStatus.CANCELED)
                    : db.GeneratedDocumentSet.Where(d => d.SourceActivity == activity && d.DocumentTemplate == template && d.DocumentStatus != DocumentStatus.CANCELED))
                .ToList()
                .FirstOrDefault(d => d.SourceActivity?.Id == activity.Id
                    || (d.SourceActivity == null && d.Activity?.PreviousActivity?.Id == activity.Id));
            if (existing != null)
            {

                added.Add(existing);
                created++;
                App.Log.Info($"CreateResultActivities: document '{template.Name}' after '{activity.Name}' already exists "
                    + $"as '{existing.DocumentNumber}' ({existing.DocumentStatus?.Code ?? "-"}) - not creating a second one.");
                continue;
            }

            added.Add(DocumentFill.Create(db, new DocumentFill.Request
            {
                Template = template,
                Deal = deal,
                Contact = activity.Contact,
                SourceActivity = activity,
            }));
            created++;
            App.Log.Info($"CreateResultActivities: document '{template.Name}' after '{activity.Name}' [{activity.ActivityState?.Code ?? "-"}].");
        }

        if (dropped.Count > 0)
            App.Log.Debug($"CreateResultActivities: '{activity.Name}' state={activity.ActivityState?.Code ?? "-"} - {dropped.Count} document(s) "
                + $"of rule '{defaultActivity.Name}' dropped for '{selectedProduct?.Name ?? "-"}': {string.Join(", ", dropped)}.");

        if (created == 0 && followUps == 0 && dropped.Count > 0)
            App.Log.Warning($"CreateResultActivities: rule '{defaultActivity.Name}' [{activity.ActivityState?.Code ?? "-"}] lists "
                + $"{dropped.Count} document(s) and none may be created for activity '{activity.Name}' (id={activity.Id}), "
                + $"product '{selectedProduct?.Name ?? "-"}' - dropped: {string.Join(", ", dropped)}. The rep has to choose "
                + "a Qualified Product, or the rule points at another branch (see StepConfigLint).");
        return added;
    }

    private static void CreateFollowUps(AppDatabase db, Activity activity,
        DefaultActivity defaultActivity, Deal deal, List<DefaultActivity> nextActivities, bool isExplicitManualChoice = false)
    {

        var unclaimedBooking = MeetingBookingUtils.FindUnclaimedBooking(db, deal);

        foreach (var next in nextActivities)
        {

            if (deal == null && StepRunner.RequiresDeal(next))
            {
                App.Log.Debug($"CreateResultActivities: step '{next.Name}' after '{activity.Name}' skipped — "
                    + "it applies to a deal and the activity has none.");
                continue;
            }

            var existingFollowUp = db.ActivitySet.Where(a => a.PreviousActivity == activity
                && a.DefaultActivity == next
                && a.ActivityState != ActivityState.CANCEL).ToList().FirstOrDefault();
            if (existingFollowUp != null)
            {
                App.Log.Info($"CreateResultActivities: follow-up '{next.Name}' after '{activity.Name}' already exists "
                    + $"as '{existingFollowUp.Name}' ({existingFollowUp.ActivityState.Code}) — not creating a second one.");
                continue;
            }

            if (!isExplicitManualChoice && SmartActivityEngine.HasRecentOrOpenDuplicate(db, deal, next))
            {
                App.Log.Info($"CreateResultActivities: follow-up '{next.Name}' on '{deal?.Name}' skipped - "
                    + "an open or <24h non-cancelled activity of this template already exists.");
                continue;
            }

            var sameStep = isExplicitManualChoice ? null : DealSteps.DoubledFollowUp(db, activity, deal, next);
            if (sameStep != null)
            {
                App.Log.Info($"CreateResultActivities: follow-up '{next.Name}' after '{activity.Name}' skipped: the step with the "
                    + $"key '{StepKeys.Of(next)}' already runs or ran on deal '{deal?.Name}' as '{sameStep.Name}' "
                    + $"({sameStep.ActivityState?.Code ?? "-"}).");
                continue;
            }

            var stepNameRoot = StepRunner.IsPlainActivity(activity?.DefaultActivity)
                ? activity
                : (StepRunner.RootOf(activity) ?? activity);
            var stepBaseName = StepRunner.IsPlainActivity(next)
                ? next.Name
                : $"{stepNameRoot.Name} - {next.Name}";

            var composedName = ActivityUtils.ComposeActivityName(stepBaseName, deal, activity.Contact);

            var created = ActivityChain.AddFollowUpActivity(db, activity, next, deal, composedName);

            if (unclaimedBooking != null
                && (created.Type == ActivityType.Meeting || created.Type == ActivityType.PhoneCall)
                && MeetingBookingUtils.AdoptBookingInto(db, created, unclaimedBooking))
            {
                unclaimedBooking = null;
            }
        }
    }

    internal static bool CarriesLiveQualification(Activity a)
    {
        if (a == null)
            return false;

        var state = a.ActivityState;
        return state == ActivityState.NEW || state == ActivityState.AI || state == ActivityState.NEXT || state == ActivityState.STAY;
    }
}
