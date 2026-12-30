namespace Closeveo;

public static class ProductFamilyUtils
{

    public const int MaxDepth = 10;

    public static List<Product> Lineage(Product product)
    {
        var lineage = new List<Product>();
        var seen = new HashSet<Guid>();
        for (var p = product; p != null && lineage.Count < MaxDepth && seen.Add(p.Id); p = p.ParentProduct)
            lineage.Add(p);
        return lineage;
    }

    public static Product Root(Product product)
    {
        var lineage = Lineage(product);
        return lineage.Count == 0 ? null : lineage[lineage.Count - 1];
    }

    public static bool IsAncestorOrSelf(Product ancestor, Product product)
        => ancestor != null && product != null && Lineage(product).Any(p => p.Id == ancestor.Id);

    public static bool IsStrictDescendant(Product ancestor, Product product)
        => ancestor != null && product != null && ancestor.Id != product.Id && IsAncestorOrSelf(ancestor, product);

    public static bool IsInLine(Product first, Product second)
        => first == null || second == null || IsAncestorOrSelf(first, second) || IsAncestorOrSelf(second, first);

    public static bool IsSameFamily(Product first, Product second)
    {
        if (first == null || second == null)
            return false;

        return Root(first)?.Id == Root(second)?.Id;
    }

    public static bool HasChildren(AppDatabase db, Product product)
        => product != null && db.ProductSet.Any(p => p.ParentProduct == product);

    public static Product SeedProduct(Activity activity, Product source)
    {
        if (source == null)
            return null;

        return BranchesIntoEditions(activity, source) ? null : source;
    }

    public static bool IsCrossFamilyQualification(Activity activity)
    {
        var qualified = activity?.Product;
        var current = CurrentProduct(activity);

        return qualified != null && current != null && !IsSameFamily(current, qualified);
    }

    public static Product CurrentProduct(Activity activity)
    {
        if (activity == null)
            return null;

        return DealSteps.WorksFor(activity)
            ?? CurrentProduct(activity.Deal, activity.DefaultActivity);
    }

    public static Product CurrentProduct(Deal deal, DefaultActivity step)
    {
        var dealProduct = deal?.Product;
        if (dealProduct != null)
            return dealProduct;

        var activityProduct = step?.Product;

        return activityProduct ?? deal?.InquirySource?.Product;
    }

    public static Product QualificationRoot(Activity activity)
        => Root(CurrentProduct(activity));

    public static Product SelectedProduct(Activity activity)
    {
        if (activity == null)
            return null;

        var current = CurrentProduct(activity);
        var qualified = activity.Product;
        if (qualified != null && (current == null || IsAncestorOrSelf(current, qualified)))
            return qualified;

        if (qualified != null && current != null && !IsSameFamily(current, qualified))
            return qualified;

        return current;
    }

    public static Product SelectedProduct(Product qualified, Deal deal, DefaultActivity step)
    {
        var current = CurrentProduct(deal, step);

        if (qualified != null && (current == null || IsAncestorOrSelf(current, qualified)))
            return qualified;

        if (qualified != null && current != null && !IsSameFamily(current, qualified))
            return qualified;

        return current;
    }

    public static bool SeedFromDeal(AppDatabase db, Activity activity)
    {
        if (activity == null)
            return false;

        var deal = activity?.Deal;
        var previous = activity?.PreviousActivity;
        var template = activity?.DefaultActivity;
        var inquirySource = deal?.InquirySource;

        var sourceProduct = deal?.Product
            ?? previous?.Product
            ?? template?.Product
            ?? inquirySource?.Product;
        var sourceTier = deal?.PriceTier ?? previous?.PriceTier;
        var changed = false;

        if (activity.Product == null)
        {
            var qualified = SeedProduct(activity, sourceProduct);
            if (qualified != null)
            {
                activity.Product = qualified;
                changed = true;
            }
            else if (sourceProduct != null)
                App.Log.Debug($"SeedFromDeal: '{activity.Name}' — product '{sourceProduct.Name}' is not pre-filled, "
                    + "this step branches into editions and the rep has to choose one.");
        }

        if (activity.PriceTier == null && sourceTier != null && !sourceTier.Archived)
        {
            var target = activity.Product ?? sourceProduct;
            if (target == null || sourceTier.Product?.Id == target.Id)
            {
                activity.PriceTier = sourceTier;
                changed = true;
            }
        }

        return changed;
    }

    public static bool IsAllowedNextActivity(Product selected, DefaultActivity next) => IsAllowedProduct(selected, next?.Product);

    public static bool IsAllowedProduct(Product selected, Product next) =>
        next == null || selected == null || IsAncestorOrSelf(next, selected);

    public static void ApplyQualificationToDeal(AppDatabase db, Activity activity, Deal deal, bool allowFamilySwitch = false)
    {
        if (db == null || activity == null || deal == null)
            return;

        if (activity.ActivityState == ActivityState.CANCEL)
            return;

        if (IsLegacyFamilySwitchNotice(activity))
            activity.ErrorMessage = "";

        var qualified = activity.Product;

        if (DealSteps.IsStepOfAnotherProduct(activity, deal))
        {
            App.Log.Debug($"ApplyQualificationToDeal: activity '{activity.Name}' is a step of '{qualified?.Name}', another "
                + $"product of deal '{deal.Name}' ('{deal.Product?.Name ?? "-"}'): the deal keeps its product and price tier.");
            return;
        }

        if (qualified != null && deal.Product != null && IsStrictDescendant(qualified, deal.Product))
        {
            App.Log.Debug($"ApplyQualificationToDeal: activity '{activity.Name}' carries '{qualified.Name}', above the "
                + $"deal's '{deal.Product.Name}' (deal '{deal.Name}') — keeping the narrower product.");
            qualified = null;
        }

        if (qualified != null && deal.Product?.Id != qualified.Id)
        {
            var sameFamily = deal.Product == null || IsSameFamily(deal.Product, qualified);

            if (!sameFamily && !allowFamilySwitch)
            {
                App.Log.Debug($"ApplyQualificationToDeal: activity '{activity.Name}' carries '{qualified.Name}' from another "
                    + $"family than deal '{deal.Name}' ('{deal.Product?.Name ?? "-"}') — the deal's product changes only when "
                    + "the activity is closed as NEXT.");
                return;
            }

            App.Log.Info($"ApplyQualificationToDeal: deal '{deal.Name}' product '{deal.Product?.Name ?? "-"}' → '{qualified.Name}'"
                + $" (activity '{activity.Name}'{(sameFamily ? "" : ", family switch by NEXT")})");
            deal.Product = qualified;
            db.SaveChanges();

            if (deal.PriceTier != null && deal.PriceTier.Product?.Id != qualified.Id)
            {
                App.Log.Info($"ApplyQualificationToDeal: deal '{deal.Name}' — price tier '{deal.PriceTier.Name}' belongs to the original product, removing it together with its items.");
                DealUtils.ApplyPriceTier(db, deal, null);
            }

            if (activity.PriceTier != null && activity.PriceTier.Product?.Id != qualified.Id)
                activity.PriceTier = null;
        }

        var tier = activity.PriceTier;

        if (tier == null)
            return;

        if (tier.Archived)
        {

            if (deal.PriceTier?.Id == tier.Id)
            {
                App.Log.Debug($"ApplyQualificationToDeal: activity '{activity.Name}' carries the archived price tier "
                    + $"'{tier.Name}', which deal '{deal.Name}' already holds — nothing to apply.");
                return;
            }

            activity.PriceTier = null;
            if (string.IsNullOrWhiteSpace(activity.ErrorMessage) || ActivityStatus.HasNotice(activity))
                activity.ErrorMessage = $"{ActivityStatus.NoticeMarker} " + Texts.In(activity.Tenant ?? deal.Tenant, () => App.Translations.Products.TierArchivedRemoved, tier.Name);
            App.Log.Warning($"ApplyQualificationToDeal: price tier '{tier.Name}' on activity '{activity.Name}' "
                + $"(deal '{deal.Name}') is archived — removed from the activity; the rep has to choose a live tier.");

            db.SaveChangesWithoutEventPropagation();
            return;
        }

        var tierChanged = deal.PriceTier?.Id != tier.Id;

        try
        {
            var copied = DealUtils.ApplyPriceTier(db, deal, tier);

            if (copied > 0 || tierChanged)
                App.Log.Info($"ApplyQualificationToDeal: deal '{deal.Name}' price tier → '{tier.Name}', {copied} item(s) copied.");
        }
        catch (Exception ex)
        {

            App.Log.Error($"ApplyQualificationToDeal: could not apply price tier '{tier.Name}' to deal '{deal.Name}'", ex);
            activity.ErrorMessage = Texts.In(activity.Tenant ?? deal.Tenant, () => App.Translations.Products.TierApplyFailed, tier.Name, ex.Message);
        }
    }

    public static int SyncOpenActivitiesFromDeal(AppDatabase db, Deal deal, bool productChanged)
    {
        if (db == null || deal == null)
            return 0;

        var open = db.ActivitySet
            .Where(a => a.Deal == deal && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI))
            .ToArray();

        var updated = 0;
        foreach (var activity in open)
        {
            if (SyncOpenActivityFromDeal(activity, deal, productChanged))
                updated++;
        }

        if (updated > 0)
        {
            db.SaveChangesWithoutEventPropagation();
            App.Log.Info($"SyncOpenActivitiesFromDeal: deal '{deal.Name}' synced {updated} open activity/activities "
                + $"(product='{deal.Product?.Name ?? "-"}', tier='{deal.PriceTier?.Name ?? "-"}').");
        }

        return updated;
    }

    internal static bool SyncOpenActivityFromDeal(Activity activity, Deal deal, bool productChanged)
    {
        if (activity == null || deal == null)
            return false;
        if (activity.ActivityState != ActivityState.NEW && activity.ActivityState != ActivityState.AI)
            return false;

        if (DealSteps.IsStepOfAnotherProduct(activity, deal))
            return false;

        var changed = false;

        if (productChanged)
        {
            if (activity.Product?.Id != deal.Product?.Id)
            {
                var targetProduct = SeedProduct(activity, deal.Product);
                if (activity.Product?.Id != targetProduct?.Id)
                {
                    activity.Product = targetProduct;
                    changed = true;
                }
            }
        }
        else
        {

            if (activity.Product != null && deal.Product != null && !IsSameFamily(deal.Product, activity.Product))
                return false;

            if (deal.Product != null && activity.Product?.Id != deal.Product.Id
                && !IsStrictDescendant(deal.Product, activity.Product))
            {
                var targetProduct = SeedProduct(activity, deal.Product);
                if (activity.Product?.Id != targetProduct?.Id)
                {
                    activity.Product = targetProduct;
                    changed = true;
                }
            }
        }

        var tierProduct = activity.Product ?? deal.Product;
        var dealTier = deal.PriceTier;

        if (dealTier == null)
        {

            if (activity.PriceTier != null && (!productChanged || tierProduct == null || activity.PriceTier.Product?.Id != tierProduct.Id))
            {
                activity.PriceTier = null;
                changed = true;
            }
        }
        else if (!dealTier.Archived && tierProduct != null && dealTier.Product?.Id == tierProduct.Id)
        {
            if (activity.PriceTier?.Id != dealTier.Id)
            {
                activity.PriceTier = dealTier;
                changed = true;
            }
        }
        else if (activity.PriceTier != null && (tierProduct == null || activity.PriceTier.Product?.Id != tierProduct.Id))
        {
            activity.PriceTier = null;
            changed = true;
        }

        return changed;
    }

    public static string DescribePendingFamilySwitch(Activity activity)
    {
        var deal = activity?.Deal;

        if (!(activity?.ActivityState == ActivityState.NEW || activity?.ActivityState == ActivityState.AI) || deal?.Product == null || !IsCrossFamilyQualification(activity))
            return null;

        var howToContinue = ExplicitNextActivity(activity) == null && !RuleContinuesInto(activity, activity.Product)
            ? " " + Texts.Format(App.Translations.Products.SwitchChooseNext, activity.Product.Name)
            : "";

        return Texts.Format(App.Translations.Products.SwitchActivity, activity.Product.Name, deal.Name, deal.Product.Name, howToContinue);
    }

    private const int PendingSwitchNamed = 3;

    public static string DescribePendingProductSwitch(AppDatabase db, Deal deal)
    {
        if (db == null || deal?.Product == null)
            return "";

        var pending = db.ActivitySet
            .Where(a => a.Deal == deal && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI) && a.Product != null
                     && (a.StepVisibility == null || a.StepVisibility != StepVisibility.SYSTEM))
            .ToArray()
            .Where(IsCrossFamilyQualification)
            .OrderBy(a => a.PlannedTo ?? DateTime.MaxValue)
            .ToArray();

        if (pending.Length == 0)
            return "";

        var keep = Texts.Format(App.Translations.Products.SwitchKeep, deal.Product.Name);

        if (pending.Length == 1)
            return Texts.Format(App.Translations.Products.SwitchDealOne, pending[0].Name, deal.Product.Name, pending[0].Product.Name, keep);

        var named = string.Join(", ", pending.Take(PendingSwitchNamed).Select(a => $"“{a.Name}” ({a.Product.Name})"));
        var rest = pending.Length > PendingSwitchNamed ? " " + Texts.Format(App.Translations.Products.SwitchAndMore, pending.Length - PendingSwitchNamed) : "";

        return Texts.Format(App.Translations.Products.SwitchDealMany, pending.Length, deal.Product.Name, named + rest, keep);
    }

    private const string LegacyFamilySwitchNoticeText = "does not belong to the family of deal";

    private static bool IsLegacyFamilySwitchNotice(Activity activity)
        => ActivityStatus.HasNotice(activity)
        && activity.ErrorMessage.IndexOf(LegacyFamilySwitchNoticeText, StringComparison.Ordinal) >= 0;

    public static IQueryable<Product> GetQualificationOptions(IQueryable<Product> products, Activity activity)
    {

        return products.OrderBy(p => p.Name);
    }

    public static IQueryable<PriceTier> GetPriceTierOptions(AppDatabase db, Activity activity)
    {
        var deal = activity?.Deal;

        return PriceTierOptions(db, SelectedProduct(activity) ?? deal?.Product, activity?.PriceTier);
    }

    public static IQueryable<PriceTier> GetPriceTierOptions(AppDatabase db, Deal deal)
        => PriceTierOptions(db, deal?.Product, deal?.PriceTier);

    public static IQueryable<PriceTier> GetPriceTierOptions(AppDatabase db, Product product, PriceTier selected)
        => PriceTierOptions(db, product, selected);

    public static IQueryable<DefaultActivity> NextActivitySelectOptions(IQueryable<DefaultActivity> set, Product selected, DefaultActivity keep)
    {
        var root = Root(selected);

        return set
            .Where(x => x == keep || (!x.Archived && (x.Product == null || x.Product == selected || x.Product == root)))
            .OrderBy(x => x.Name);
    }

    public static bool HasPriceTierForNext(Activity activity)
        => activity?.Product?.PriceTiers?.Any(t => !t.Archived) == true;

    private static IQueryable<PriceTier> PriceTierOptions(AppDatabase db, Product product, PriceTier selected)
    {
        if (product == null)
            return selected == null
                ? db.PriceTierSet.Where(t => false)
                : db.PriceTierSet.Where(t => t == selected);

        var source = Lineage(product).FirstOrDefault(p => p.PriceTiers != null && p.PriceTiers.Any(t => !t.Archived)) ?? product;

        return db.PriceTierSet
            .Where(t => (t.Product == source && !t.Archived) || (selected != null && t == selected))
            .OrderBy(t => t.Order)
            .ThenBy(t => t.Name);
    }

    public static IQueryable<DefaultActivity> GetNextActivityOptions(AppDatabase db, Product product, Tenant tenant)
    {
        var line = new HashSet<Guid>(Lineage(product).Select(p => p.Id));
        return Scope.OfTenant(db, tenant, db.DefaultActivitySet).Where(a => !a.Archived).ToList()
            .Where(a => a.Product == null || line.Contains(a.Product.Id))
            .OrderBy(a => a.Name)
            .AsQueryable();
    }

    public static List<Product> ProductsOfTenant(AppDatabase db, Tenant tenant)
        => Scope.OfTenant(db, tenant, db.ProductSet).ToList();

    public static IQueryable<DefaultActivity> TemplateOptions(IQueryable<DefaultActivity> templates, Product product, DefaultActivity keep, ActivityType type = null,
        bool manualOnly = false)
        => InLine(templates.ToList(), product, keep, t => t.Product, t => t.Archived, t => t.Name,
            t => (type == null || t.Type == type)
                 && (!manualOnly || (!t.ImplicitStep && t.StepVisibility != StepVisibility.SYSTEM && !ActivityUtils.IsDocumentTemplate(t))));

    public static IQueryable<PromptSetting> PromptOptions(IQueryable<PromptSetting> prompts, Product product, PromptSetting keep)
        => InLine(prompts.ToList(), product, keep, p => p.Product, p => p.Archived, p => p.Name, null);

    public static IQueryable<PromptSetting> PromptOptions(IQueryable<PromptSetting> prompts, Product product, Product parent, PromptSetting keep)
    {
        var line = new HashSet<Guid>(Lineage(parent).Select(p => p.Id));
        if (product != null)
            line.Add(product.Id);

        return InLine(prompts.ToList(), line, keep, p => p.Product, p => p.Archived, p => p.Name, null);
    }

    public static IQueryable<DocumentTemplate> DocumentTemplateOptions(IQueryable<DocumentTemplate> templates, Product product, DocumentTemplate keep)
        => InLine(templates.ToList(), product, keep, d => d.Product, d => d.Archived, d => d.Name, null);

    private static IQueryable<T> InLine<T>(List<T> rows, Product product, T keep, Func<T, Product> productOf,
        Func<T, bool> archived, Func<T, string> name, Func<T, bool> extra) where T : class, Jetveo.Runtime.Api.Data.IEntity
        => InLine(rows, new HashSet<Guid>(Lineage(product).Select(p => p.Id)), keep, productOf, archived, name, extra);

    private static IQueryable<T> InLine<T>(List<T> rows, HashSet<Guid> line, T keep, Func<T, Product> productOf,
        Func<T, bool> archived, Func<T, string> name, Func<T, bool> extra) where T : class, Jetveo.Runtime.Api.Data.IEntity
    {
        return rows
            .Where(x => (keep != null && x.Id == keep.Id)
                || (!archived(x) && (extra == null || extra(x))
                    && (productOf(x) == null || line.Contains(productOf(x).Id))))
            .OrderBy(name)
            .AsQueryable();
    }

    public static IQueryable<DefaultActivity> GetAvailableNextActivities(IQueryable<DefaultActivity> templates, ActivityRules rule)
    {
        var product = rule?.DefaultActivity?.Product;
        return templates.Where(a => !a.Archived).ToList()
            .Where(a => (!ActivityUtils.IsDocumentTemplate(a) || (rule?.NextActivities?.Any(n => n.Id == a.Id) == true && !StepRunner.IsDocumentStep(a)))
                && InRuleScope(product, a.Product))
            .OrderBy(a => a.Name)
            .AsQueryable();
    }

    public static IQueryable<DocumentTemplate> GetAvailableNextTemplates(IQueryable<DocumentTemplate> templates, ActivityRules rule)
    {
        var product = rule?.DefaultActivity?.Product;
        var listed = new HashSet<Guid>((rule?.NextTemplates ?? Enumerable.Empty<DocumentTemplate>())
            .Where(t => t != null).Select(t => t.Id));
        return templates.ToList()
            .Where(t => listed.Contains(t.Id) || (!t.Archived && InRuleScope(product, t.Product)))
            .OrderBy(t => t.Name)
            .AsQueryable();
    }

    internal static bool InRuleScope(Product owner, Product next) =>
        next == null || (owner != null && !IsOtherBranch(owner, next));

    internal static bool IsOtherBranch(Product owner, Product next) =>
        owner != null && next != null && IsSameFamily(owner, next) && !IsInLine(owner, next);

    public static bool RequiresQualificationProduct(AppDatabase db, Activity activity)
    {
        var current = CurrentProduct(activity);
        if (current == null)
            return false;

        return BranchesIntoEditions(activity, current);
    }

    private static bool BranchesIntoEditions(Activity activity, Product product)
    {
        var defaultActivity = activity.DefaultActivity;

        var nextRule = defaultActivity?.ActivityRules?.FirstOrDefault(r => r.ActivityState == ActivityState.NEXT);
        return NextProducts(nextRule).Any(p => IsStrictDescendant(product, p));
    }

    internal static IEnumerable<Product> NextProducts(ActivityRules rule) =>
        (rule?.NextActivities ?? Enumerable.Empty<DefaultActivity>()).Select(a => a?.Product)
            .Concat((rule?.NextTemplates ?? Enumerable.Empty<DocumentTemplate>()).Select(t => t?.Product))
            .Where(p => p != null);

    public static DefaultActivity ExplicitNextActivity(Activity activity) => activity?.NextActivity;

    private static bool RuleContinuesInto(Activity activity, Product qualified)
    {
        var nextRule = activity?.DefaultActivity?.ActivityRules?.FirstOrDefault(r => r.ActivityState == ActivityState.NEXT);

        return NextProducts(nextRule).Any(p => IsAllowedProduct(qualified, p));
    }

    public static bool CanMoveNext(AppDatabase db, Activity activity)
    {

        if (IsCrossFamilyQualification(activity))
        {
            var explicitNext = ExplicitNextActivity(activity);
            if (explicitNext != null)
                return IsAllowedNextActivity(activity.Product, explicitNext);

            return RuleContinuesInto(activity, activity.Product);
        }

        if (!RequiresQualificationProduct(db, activity))
            return true;

        var current = CurrentProduct(activity);
        var selected = activity.Product;
        if (!IsStrictDescendant(current, selected))
            return false;

        var defaultActivity = activity.DefaultActivity;

        var nextRule = defaultActivity?.ActivityRules?.FirstOrDefault(r => r.ActivityState == ActivityState.NEXT);
        return NextProducts(nextRule).Any(p => IsStrictDescendant(current, p) && IsAncestorOrSelf(p, selected));
    }

    public static bool TryValidateNext(AppDatabase db, Activity activity, out string error)
    {
        error = null;
        if (activity?.ActivityState != ActivityState.NEXT)
            return true;

        if (IsCrossFamilyQualification(activity))
        {
            var qualified = activity.Product;
            var explicitNext = ExplicitNextActivity(activity);
            if (explicitNext == null)
            {

                if (RuleContinuesInto(activity, qualified))
                    return true;

                error = Texts.Format(App.Translations.Products.SwitchOutsideFamily, qualified.Name, Root(CurrentProduct(activity))?.Name ?? "-");
                return false;
            }

            if (!IsAllowedNextActivity(qualified, explicitNext))
            {
                error = Texts.Format(App.Translations.Products.NextNotOfProduct, explicitNext.Name, qualified.Name);
                return false;
            }

            return true;
        }

        if (!RequiresQualificationProduct(db, activity))
            return true;

        var current = CurrentProduct(activity);
        if (activity.Product == null)
        {
            error = Texts.Format(App.Translations.Products.SelectProductUnder, current?.Name);
            return false;
        }

        if (!IsStrictDescendant(current, activity.Product))
        {
            error = Texts.Format(App.Translations.Products.ProductNotUnder, activity.Product.Name, current?.Name);
            return false;
        }

        if (!CanMoveNext(db, activity))
        {
            error = Texts.Format(App.Translations.Products.NoFollowUpForEdition, activity.Product.Name);
            return false;
        }

        return true;
    }

    public static IQueryable<Product> GetPossibleParents(IQueryable<Product> products, Product product)
        => products.ToList()
            .Where(p => product == null || (p.Id == product.ParentProduct?.Id) || IsValidParent(product, p))
            .OrderBy(p => p.Name)
            .AsQueryable();

    public static bool IsValidParent(Product product, Product parent)
        => parent == null
           || (product != null && parent.Id != product.Id && !IsAncestorOrSelf(product, parent)
               && Lineage(parent).Count < MaxDepth - 1);
}
