namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

public static class StepKeys
{
    public const int MaxLength = 80;

    public static string Normalize(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";

        var key = new StringBuilder();
        var gap = false;
        foreach (var c in text.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;
            if (!char.IsLetterOrDigit(c))
            {
                gap = true;
                continue;
            }
            var joined = gap && key.Length > 0;
            if (key.Length + (joined ? 2 : 1) > MaxLength)
                break;
            if (joined)
                key.Append('-');
            gap = false;
            key.Append(c);
        }
        return key.ToString().Normalize(NormalizationForm.FormC);
    }

    public static string FromName(string name) => Normalize(name);

    public static string Of(DefaultActivity step)
    {
        if (step == null)
            return "";
        var own = Normalize(step.Key);
        return own.Length > 0 ? own : FromName(step.Name);
    }

    public static bool IsDefault(DefaultActivity step)
    {
        var own = Normalize(step?.Key);
        return own.Length == 0 || own == FromName(step?.Name);
    }

    public static bool Same(DefaultActivity first, DefaultActivity second)
    {
        var key = Of(first);
        return key.Length > 0 && key == Of(second);
    }

    public static bool Stamp(DefaultActivity step)
    {
        if (step == null)
            return false;
        var typed = Normalize(step.Key);
        var key = typed.Length > 0 ? typed : FromName(step.Name);
        if (step.Key != null && string.Equals(step.Key, key, StringComparison.Ordinal))
            return false;
        step.Key = key;
        return true;
    }
}

public static class DealSteps
{

    public static List<Product> OtherProcessProducts(Deal deal, IEnumerable<DealItem> items = null)
    {
        var products = new List<Product>();
        if (deal?.Product == null)
            return products;
        foreach (var item in (items ?? deal.DealItems ?? Enumerable.Empty<DealItem>()).Where(i => i != null).OrderBy(i => i.Order))
        {
            var product = SalesOrders.ProductOf(item);
            if (product != null && DealProductRule.IsOtherProcess(deal, product) && products.All(p => p.Id != product.Id))
                products.Add(product);
        }
        return products;
    }

    public static Product ItemProductOf(Deal deal, Product product, IEnumerable<DealItem> items = null)
    {
        if (deal?.Product == null || product == null || !DealProductRule.IsOtherProcess(deal, product))
            return null;
        var sold = OtherProcessProducts(deal, items).Where(p => ProductFamilyUtils.IsSameFamily(p, product)).ToList();
        return sold.FirstOrDefault(p => ProductFamilyUtils.IsInLine(p, product)) ?? sold.FirstOrDefault();
    }

    public static bool IsStepOfAnotherProduct(Activity activity) => IsStepOfAnotherProduct(activity, activity?.Deal);

    public static bool IsStepOfAnotherProduct(Activity activity, Deal deal)
        => activity != null && activity.ItemProductStep && activity.Product != null
            && DealProductRule.IsOtherProcess(deal, activity.Product);

    public static Product WorksFor(Activity activity)
        => IsStepOfAnotherProduct(activity) ? ItemProductOf(activity.Deal, activity.Product) ?? activity.Product : null;

    internal static HashSet<string> KeysOf(IEnumerable<Activity> activities)
        => new HashSet<string>((activities ?? Enumerable.Empty<Activity>())
            .Where(a => a?.DefaultActivity != null && a.ActivityState != ActivityState.CANCEL
                && IsKeyedStep(a.DefaultActivity))
            .Select(a => StepKeys.Of(a.DefaultActivity))
            .Where(k => k.Length > 0), StringComparer.Ordinal);

    internal static List<DefaultActivity> MissingSteps(IEnumerable<DefaultActivity> entry, IEnumerable<Activity> onDeal)
    {
        var keys = KeysOf(onDeal);
        var missing = new List<DefaultActivity>();
        foreach (var step in (entry ?? Enumerable.Empty<DefaultActivity>()).Where(s => s != null))
        {
            if (!IsKeyedStep(step))
            {
                missing.Add(step);
                continue;
            }
            var key = StepKeys.Of(step);
            if (key.Length == 0 || keys.Add(key))
                missing.Add(step);
        }
        return missing;
    }

    internal static Activity SameStepOfAnotherProcess(DefaultActivity next, Product product, IEnumerable<Activity> onDeal)
    {
        var key = StepKeys.Of(next);
        if (key.Length == 0)
            return null;
        return (onDeal ?? Enumerable.Empty<Activity>()).FirstOrDefault(a => a?.DefaultActivity != null
            && a.ActivityState != ActivityState.CANCEL
            && IsKeyedStep(a.DefaultActivity)
            && !(a.ItemProductStep && ProductFamilyUtils.IsSameFamily(a.Product, product))
            && StepKeys.Of(a.DefaultActivity) == key);
    }

    internal static bool IsKeyedStep(DefaultActivity step)
        => step != null && !step.ImplicitStep && StepRunner.IsPlainActivity(step);

    public static Activity DoubledFollowUp(AppDatabase db, Activity source, Deal deal, DefaultActivity next)
    {
        if (db == null || deal == null || !IsKeyedStep(next) || !IsStepOfAnotherProduct(source, deal))
            return null;
        return SameStepOfAnotherProcess(next, source.Product, db.ActivitySet.Where(a => a.Deal == deal).ToList());
    }

    internal static bool IsNotStarted(Activity activity)
        => activity != null
            && (activity.ActivityState == ActivityState.NEW || activity.ActivityState == ActivityState.AI)
            && string.IsNullOrWhiteSpace(activity.AudioTranscript)
            && string.IsNullOrWhiteSpace(activity.ActivitySummary)
            && activity.EmailSentAt == null
            && string.IsNullOrWhiteSpace(activity.VoipCallId)
            && string.IsNullOrWhiteSpace(activity.MeetingId)
            && string.IsNullOrWhiteSpace(activity.MeetingExternalEventId)
            && string.IsNullOrWhiteSpace(activity.MeetingCalendarId);

    internal static List<Activity> OrphanedSteps(Product main, ICollection<Guid> soldProcesses, IEnumerable<Activity> activities)
    {
        var orphans = new List<Activity>();
        if (main == null)
            return orphans;
        foreach (var activity in (activities ?? Enumerable.Empty<Activity>()).Where(a => a != null))
        {
            var product = activity.Product;
            if (!activity.ItemProductStep || product == null || ProductFamilyUtils.IsSameFamily(main, product))
                continue;
            var process = ProductFamilyUtils.Root(product);
            if (process != null && !(soldProcesses?.Contains(process.Id) ?? false))
                orphans.Add(activity);
        }
        return orphans;
    }

    internal static List<DefaultActivity> EntryStepsOf(AppDatabase db, Deal deal, Product product, DealStage stage)
    {
        var steps = new List<DefaultActivity>();
        if (db == null || deal == null || product == null || stage == null)
            return steps;

        var ownerTenant = deal.Tenant;
        if (ownerTenant == null)
            return steps;

        var scopedSettings = Scope.OfTenant(db, ownerTenant, db.DealSettingSet);
        List<DefaultActivity> Of(Product owner) => scopedSettings
            .Where(s => s.Product == owner && s.DealStage == stage && s.DefaultActivity != null && !s.Archived)
            .ToList()
            .OrderBy(s => s.Name, StringComparer.Ordinal)
            .Select(s => s.DefaultActivity)
            .Where(t => !t.Archived && DealQualification.SameTenant(ownerTenant, t.Tenant))
            .ToList();

        steps = Of(product);
        var root = ProductFamilyUtils.Root(product);
        if (steps.Count == 0 && root != null && root.Id != product.Id)
            steps = Of(root);
        return steps;
    }

    private static bool TakesSteps(Deal deal)
        => deal?.Product != null && deal.Owner != null && deal.DealStage != null
            && deal.DealStage != DealStage._7WON && deal.DealStage != DealStage._9LOST && deal.DealStage != DealStage._8MERGED;

    public static int StartSteps(AppDatabase db, Deal deal, Product product, DealItem item = null)
    {
        if (db == null || product == null || !TakesSteps(deal) || !DealProductRule.IsOtherProcess(deal, product))
            return 0;

        lock (GateOf(deal))
        {
            var entry = EntryStepsOf(db, deal, product, deal.DealStage);
            if (entry.Count == 0)
            {
                App.Log.Debug($"DealSteps: product '{product.Name}' on deal '{deal.Name}' has no entry step for stage "
                    + $"'{deal.DealStage.Code}'.");
                return 0;
            }

            var onDeal = db.ActivitySet.Where(a => a.Deal == deal).ToList();
            var missing = MissingSteps(entry, onDeal);
            var skipped = entry.Where(s => missing.All(m => m.Id != s.Id)).ToList();
            if (skipped.Count > 0)
                App.Log.Info($"DealSteps: deal '{deal.Name}', product '{product.Name}', stage '{deal.DealStage.Code}': "
                    + $"{skipped.Count} entry step(s) not created, their key already runs or ran on the deal: "
                    + string.Join(", ", skipped.Select(s => $"'{s.Name}' ({StepKeys.Of(s)})")) + ".");
            if (missing.Count == 0)
                return 0;

            var tier = TierOf(item, product);
            foreach (var template in missing)
            {
                var assignee = template.DefaultAssignmentTo ?? deal.Owner;
                var born = new Activity
                {
                    Name = ActivityUtils.ComposeActivityName(template.Name, deal, deal.Contact),
                    AssignedTo = assignee,
                    PlannedTo = CallPlanner.PlanFor(assignee, DateTime.Now.AddDays(template.DaysOffset)),
                    Duration = CallPlanner.TemplateDuration(template),
                    Description = template.Description ?? "",
                    Deal = deal,
                    Contact = deal.Contact,
                    Type = template.Type,
                    DealStage = deal.DealStage,
                    DefaultActivity = template,
                    Tenant = deal.Tenant,
                    StepVisibility = template.StepVisibility,

                    Product = product,
                    PriceTier = tier,
                    ItemProductStep = true,
                };

                AiOwnership.ApplyBirthState(db, born, template);
                var activity = db.ActivitySet.Add(born);
                ProductFamilyUtils.SeedFromDeal(db, activity);
            }

            db.SaveChanges();
            App.Log.Info($"DealSteps: deal '{deal.Name}', product '{product.Name}', stage '{deal.DealStage.Code}': "
                + $"{missing.Count} entry step(s) created: " + string.Join(", ", missing.Select(s => $"'{s.Name}'")) + ".");
            return missing.Count;
        }
    }

    private static PriceTier TierOf(DealItem item, Product product)
    {
        var tier = item?.PriceTier ?? item?.PriceItem?.PriceTier;
        return tier != null && !tier.Archived && tier.Product?.Id == product.Id ? tier : null;
    }

    public static int OnItemAdded(AppDatabase db, DealItem item)
    {
        var deal = item?.Deal;
        var product = SalesOrders.ProductOf(item);
        if (db == null || deal == null || product == null)
            return 0;
        return StartSteps(db, deal, product, item);
    }

    public static int OnStageChanged(AppDatabase db, Deal deal)
    {
        if (db == null || !TakesSteps(deal))
            return 0;
        var items = db.DealItemSet.Where(i => i.Deal == deal).ToList();
        var created = 0;
        foreach (var product in OtherProcessProducts(deal, items))
            created += StartSteps(db, deal, product,
                items.Where(i => SalesOrders.ProductOf(i)?.Id == product.Id).OrderBy(i => i.Order).FirstOrDefault());
        return created;
    }

    public static int OnItemRemoved(AppDatabase db, Deal deal)
    {
        if (db == null || deal?.Product == null)
            return 0;

        lock (GateOf(deal))
        {
            var sold = new HashSet<Guid>(db.DealItemSet.Where(i => i.Deal == deal).ToList()
                .Select(SalesOrders.ProductOf)
                .Select(ProductFamilyUtils.Root)
                .Where(p => p != null)
                .Select(p => p.Id));
            var open = db.ActivitySet
                .Where(a => a.Deal == deal && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI))
                .ToList();

            var cancelled = new List<Activity>();
            foreach (var activity in OrphanedSteps(deal.Product, sold, open))
            {
                if (!IsNotStarted(activity) || ActivityEvidence.HasAnyRecording(db, activity))
                {
                    App.Log.Info($"DealSteps: '{activity.Name}' on deal '{deal.Name}' stays open although its product "
                        + $"'{activity.Product?.Name}' left the deal: the step has already started.");
                    continue;
                }

                if (!activity.CanChangeState(ActivityState.CANCEL))
                    continue;
                activity.ActivityState = ActivityState.CANCEL;
                activity.WaitingForPreviousActivity = false;
                cancelled.Add(activity);
            }

            if (cancelled.Count > 0)
            {
                db.SaveChangesWithoutEventPropagation();
                foreach (var activity in cancelled)
                {
                    var queued = db.EngineRunSet
                        .Where(r => r.Activity == activity
                            && (r.State == EngineQueue.Queued || r.State == EngineQueue.Waiting))
                        .ToList();
                    foreach (var run in queued)
                        EngineQueue.Cancel(db, run, "its product left the deal");
                }
                App.Log.Info($"DealSteps: deal '{deal.Name}': {cancelled.Count} step(s) nobody started cancelled, their "
                    + $"product left the deal: {string.Join(", ", cancelled.Select(a => $"'{a.Name}'"))}.");
            }
            return cancelled.Count;
        }
    }

    private static readonly Dictionary<Guid, object> GateByDeal = new Dictionary<Guid, object>();

    internal static object GateOf(Deal deal)
    {
        lock (GateByDeal)
        {
            if (!GateByDeal.TryGetValue(deal.Id, out var gate))
            {
                gate = new object();
                GateByDeal[deal.Id] = gate;
            }
            return gate;
        }
    }
}
