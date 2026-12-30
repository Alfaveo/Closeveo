namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class DealSplitMerge
{
    public sealed class SplitResult
    {
        public Deal SourceDeal;
        public Deal NewDeal;
        public int MovedItems;
        public int MovedActivities;
    }

    public sealed class MergeResult
    {
        public Deal SourceDeal;
        public Deal TargetDeal;
        public int MovedItems;
        public int MovedActivities;
        public int MovedDocuments;
        public int MovedOrders;
        public int MovedAttachments;
    }

    [ThreadStatic] private static bool mergingDeal;
    public static bool MergingDeal => mergingDeal;

    public static bool MayCreate(AppDatabase db, IBusinessContext ctx, Deal deal)
    {
        if (deal == null || TenantContext.IsTechnical(ctx)) return true;
        return deal.DealStage != DealStage._8MERGED && deal.MergedInto == null && !deal.MergedAt.HasValue;
    }

    public static bool MayUpdate(AppDatabase db, IBusinessContext ctx, Deal deal)
    {
        if (deal == null || TenantContext.IsTechnical(ctx)) return true;
        if (deal.DealStage == DealStage._8MERGED) return false;
        if (db == null) return deal.MergedInto == null && !deal.MergedAt.HasValue;
        var id = deal.Id;
        var stored = db.DealSet
            .Where(d => d.Id == id)
            .Select(d => new
            {
                Stage = d.DealStage != null ? d.DealStage.Code : null,
                MergedIntoId = d.MergedInto != null ? (Guid?)d.MergedInto.Id : null,
                d.MergedAt,
            })
            .FirstOrDefault();
        if (stored == null)
            return deal.MergedInto == null && !deal.MergedAt.HasValue;
        if (stored.Stage == DealQualification.MergedCode) return false;
        if (deal.MergedInto?.Id != stored.MergedIntoId || deal.MergedAt != stored.MergedAt) return false;
        return true;
    }

    public static bool IsClosedStage(string stageCode)
        => stageCode == "7WON" || stageCode == "9LOST" || stageCode == DealQualification.MergedCode;

    public static bool IsOpenStage(string stageCode)
        => !string.IsNullOrEmpty(stageCode) && !IsClosedStage(stageCode);

    public static bool IsClosed(Deal deal)
        => deal != null && (deal.DealStage == DealStage._7WON
            || deal.DealStage == DealStage._9LOST
            || deal.DealStage == DealStage._8MERGED);

    public static bool IsOpen(Deal deal)
        => deal != null && deal.DealStage != null && !IsClosed(deal);

    public static bool IsMerged(Deal deal)
        => deal != null && deal.DealStage == DealStage._8MERGED;

    public static List<Product> SplittableProducts(Deal deal, IEnumerable<DealItem> items)
    {
        if (!IsOpen(deal) || DealQualification.IsInquiry(deal) || deal.Product == null)
            return new List<Product>();
        return DealSteps.OtherProcessProducts(deal, items);
    }

    public static List<Product> SplittableProducts(AppDatabase db, Deal deal)
    {
        if (db == null || !IsOpen(deal) || DealQualification.IsInquiry(deal) || deal.Product == null)
            return new List<Product>();
        var items = db.DealItemSet.Where(i => i.Deal == deal).ToList();
        return SplittableProducts(deal, items);
    }

    public static bool CanSplit(AppDatabase db, Deal deal)
        => SplittableProducts(db, deal).Count > 0;

    internal static List<DealItem> SelectItemsToSplit(Deal source, Product product, IEnumerable<DealItem> items)
    {
        if (!IsOpen(source) || DealQualification.IsInquiry(source) || source.Product == null || product == null)
            return new List<DealItem>();
        if (ProductFamilyUtils.IsSameFamily(source.Product, product))
            return new List<DealItem>();
        return (items ?? Enumerable.Empty<DealItem>())
            .Where(i => i != null)
            .Where(i =>
            {
                var p = SalesOrders.ProductOf(i);
                return p != null && ProductFamilyUtils.IsSameFamily(p, product);
            })
            .OrderBy(i => i.Order)
            .ToList();
    }

    internal static List<Activity> SelectActivitiesToSplit(
        Deal source,
        Product product,
        IEnumerable<Activity> activities,
        Func<Activity, bool> hasRecording = null,
        Func<Activity, bool> hasDocument = null)
    {
        if (!IsOpen(source) || DealQualification.IsInquiry(source) || source.Product == null || product == null)
            return new List<Activity>();
        if (ProductFamilyUtils.IsSameFamily(source.Product, product))
            return new List<Activity>();

        var list = new List<Activity>();
        foreach (var act in (activities ?? Enumerable.Empty<Activity>()).Where(a => a != null))
        {
            if (act.Product == null || !ProductFamilyUtils.IsSameFamily(act.Product, product))
                continue;
            if (!DealSteps.IsNotStarted(act))
                continue;
            if (hasRecording != null && hasRecording(act))
                continue;
            if (act.GeneratedDocument != null || (hasDocument != null && hasDocument(act)))
                continue;
            list.Add(act);
        }
        return list;
    }

    internal static bool ResolveMergeDirection(Deal first, Deal second, Deal leading, out Deal source, out Deal target)
    {
        source = null;
        target = null;
        if (first == null || second == null || first.Id == second.Id)
            return false;
        if (leading == null)
        {
            if (DealQualification.IsInquiry(first) && !DealQualification.IsInquiry(second))
            {
                target = second;
                source = first;
                return true;
            }
            target = first;
            source = second;
            return true;
        }
        if (leading.Id == first.Id)
        {
            target = first;
            source = second;
            return true;
        }
        if (leading.Id == second.Id)
        {
            target = second;
            source = first;
            return true;
        }
        return false;
    }

    internal static bool IsQualifiedIntoInquiry(Deal source, Deal target)
        => source != null && target != null && !DealQualification.IsInquiry(source) && DealQualification.IsInquiry(target);

    internal static void ClearDanglingPreviousLinks(IEnumerable<Activity> stayingActivities, ISet<Guid> movedActivityIds)
    {
        if (stayingActivities == null || movedActivityIds == null || movedActivityIds.Count == 0)
            return;
        foreach (var act in stayingActivities)
        {
            if (act != null && !movedActivityIds.Contains(act.Id)
                && act.PreviousActivity != null && movedActivityIds.Contains(act.PreviousActivity.Id))
            {
                act.PreviousActivity = null;
                act.WaitingForPreviousActivity = false;
            }
        }
    }

    internal static decimal MergeManualValues(decimal targetValue, decimal sourceValue)
        => sourceValue > 0m ? targetValue + sourceValue : targetValue;

    public static bool DifferentProcesses(Deal a, Deal b)
        => a?.Product != null && b?.Product != null && !ProductFamilyUtils.IsSameFamily(a.Product, b.Product);

    internal static DealStage SplitStageOf(Deal source)
    {
        var stage = source?.DealStage;
        if (stage == null || stage == DealStage._0NONE || IsClosed(source))
            return DealStage._1SCREENING;
        return stage;
    }

    public static IQueryable<Product> SplittableProductOptions(AppDatabase db, IBusinessContext ctx, Deal deal)
    {
        if (db == null || deal == null || !Scope.CanViewDeal(db, ctx, deal))
            return db.ProductSet.Where(p => false);
        var ids = SplittableProducts(db, deal).Select(p => p.Id).ToList();
        if (ids.Count == 0)
            return db.ProductSet.Where(p => false);
        return Scope.Products(db.ProductSet, db, ctx)
            .Where(p => ids.Contains(p.Id))
            .OrderBy(p => p.Name);
    }

    public static string SplitPreviewNote(AppDatabase db, IBusinessContext ctx, Deal deal, Product product)
    {
        if (db == null || deal == null || product == null || !Scope.CanViewDeal(db, ctx, deal) || !Scope.CanUse(db, ctx, product))
            return "";
        var items = SelectItemsToSplit(deal, product, db.DealItemSet.Where(i => i.Deal == deal).ToList());
        if (items.Count == 0)
            return "";
        var tenant = deal.Tenant;
        var activities = SelectActivitiesToSplit(
            deal,
            product,
            Scope.OfTenant(db, tenant, db.ActivitySet).Where(a => a.Deal == deal).ToList(),
            a => ActivityEvidence.HasAnyRecording(db, a),
            a => Scope.OfTenant(db, tenant, db.GeneratedDocumentSet).Any(d => d.Activity == a));
        return Texts.Format(App.Translations.Deals.SplitSummaryNote, DealGroup.Plain(product.Name), items.Count, activities.Count);
    }

    public static bool CanShowLeadingChoice(AppDatabase db, IBusinessContext ctx, Deal deal, Deal other)
        => db != null && deal != null && other != null && deal.Id != other.Id
            && IsOpen(deal) && IsOpen(other)
            && Scope.CanViewDeal(db, ctx, deal) && Scope.CanViewDeal(db, ctx, other);

    public static IQueryable<Deal> MergeCandidateOptions(AppDatabase db, IBusinessContext ctx, Deal deal)
    {
        if (db == null || deal == null || !Scope.CanViewDeal(db, ctx, deal) || !IsOpen(deal))
            return db.DealSet.Where(d => false);
        var dealId = deal.Id;
        return Scope.Deals(db.DealSet, db, ctx)
            .Where(d => d.Id != dealId
                && d.DealStage != DealStage._7WON
                && d.DealStage != DealStage._9LOST
                && d.DealStage != DealStage._8MERGED)
            .OrderBy(d => d.Name);
    }

    public static IQueryable<Deal> LeadingDealOptions(AppDatabase db, IBusinessContext ctx, Deal deal, Deal other)
    {
        if (!CanShowLeadingChoice(db, ctx, deal, other))
            return db.DealSet.Where(d => false);
        var idA = deal.Id;
        var idB = other.Id;
        if (DealQualification.IsInquiry(deal) && !DealQualification.IsInquiry(other))
            return Scope.Deals(db.DealSet, db, ctx).Where(d => d.Id == idB);
        if (!DealQualification.IsInquiry(deal) && DealQualification.IsInquiry(other))
            return Scope.Deals(db.DealSet, db, ctx).Where(d => d.Id == idA);
        return Scope.Deals(db.DealSet, db, ctx)
            .Where(d => d.Id == idA || d.Id == idB)
            .OrderBy(d => d.Name);
    }

    public static string MergePreviewNote(AppDatabase db, IBusinessContext ctx, Deal deal, Deal other)
    {
        if (!CanShowLeadingChoice(db, ctx, deal, other))
            return "";
        var procA = DealGroup.Plain(ProductFamilyUtils.Root(deal.Product)?.Name ?? deal.Product?.Name ?? "-");
        var procB = DealGroup.Plain(ProductFamilyUtils.Root(other.Product)?.Name ?? other.Product?.Name ?? "-");
        var text = DifferentProcesses(deal, other)
            ? Texts.Format(App.Translations.Deals.MergeDifferentProcessesNote, procA, procB)
            : Texts.Format(App.Translations.Deals.MergeSameProcessNote, procA);
        if (deal.Company != null && other.Company != null && deal.Company.Id != other.Company.Id)
            text += "\n\n" + Texts.Format(App.Translations.Deals.MergeDifferentCompaniesWarning,
                DealGroup.Plain(deal.Company.Name), DealGroup.Plain(other.Company.Name));
        return text;
    }

    public static string MergedBanner(AppDatabase db, IBusinessContext ctx, Deal deal)
    {
        if (deal == null || deal.DealStage != DealStage._8MERGED)
            return "";
        var target = deal.MergedInto;
        if (target != null && db != null && Scope.CanViewDeal(db, ctx, target))
        {
            if (deal.MergedAt.HasValue)
                return Texts.Format(App.Translations.Deals.MergedBannerWithTargetAndDate,
                    target.Name ?? "", deal.MergedAt.Value.ToString("d. M. yyyy"));
            return Texts.Format(App.Translations.Deals.MergedBannerWithTarget, target.Name ?? "");
        }
        return App.Translations.Deals.MergedBannerGeneric;
    }

    public static SplitResult SplitProduct(
        AppDatabase db,
        Deal source,
        Product product,
        AppUser actor,
        string newDealName = null)
    {
        if (db == null)
            throw new ArgumentNullException(nameof(db));
        if (source == null)
            throw new BusinessException(App.Translations.Deals.SourceDealMissing);
        if (product == null)
            throw new BusinessException(App.Translations.Deals.SplitSelectProduct);

        lock (DealSteps.GateOf(source))
        {
            var storedStage = db.DealSet
                .Where(d => d.Id == source.Id)
                .Select(d => d.DealStage != null ? d.DealStage.Code : null)
                .FirstOrDefault();
            if (IsClosed(source) || (storedStage != null && IsClosedStage(storedStage)))
                throw new BusinessException(App.Translations.Deals.SplitRequiresOpenDeal);
            if (DealQualification.IsInquiry(source) || storedStage == DealQualification.InquiryCode)
                throw new BusinessException(App.Translations.Deals.CannotSplitInquiry);
            if (source.Product == null || ProductFamilyUtils.IsSameFamily(source.Product, product))
                throw new BusinessException(App.Translations.Deals.SplitSameFamily);

            var tenant = source.Tenant;
            if (tenant == null)
                throw new BusinessException(App.Translations.Deals.MergeDifferentTenants);
            if (!DealQualification.SameTenant(source.Tenant, product.Tenant))
                throw new BusinessException(App.Translations.Deals.MergeDifferentTenants);

            var allItems = db.DealItemSet.Where(i => i.Deal == source).ToList();
            var itemsToMove = SelectItemsToSplit(source, product, allItems);
            if (itemsToMove.Count == 0)
                throw new BusinessException(App.Translations.Deals.SplitNoItemsForProduct);

            var dealProduct = ProductFamilyUtils.HasChildren(db, product)
                ? (itemsToMove.Select(SalesOrders.ProductOf).FirstOrDefault(p => p != null && !ProductFamilyUtils.HasChildren(db, p)) ?? product)
                : product;
            if (!DealQualification.SameTenant(source.Tenant, dealProduct.Tenant))
                throw new BusinessException(App.Translations.Deals.MergeDifferentTenants);

            var allActivities = Scope.OfTenant(db, tenant, db.ActivitySet).Where(a => a.Deal == source).ToList();
            var activitiesToMove = SelectActivitiesToSplit(
                source,
                product,
                allActivities,
                a => ActivityEvidence.HasAnyRecording(db, a),
                a => Scope.OfTenant(db, tenant, db.GeneratedDocumentSet).Any(d => d.Activity == a));

            var movedTier = itemsToMove
                .Select(i => i.PriceTier ?? i.PriceItem?.PriceTier)
                .FirstOrDefault(t => t != null && !t.Archived && t.Product?.Id == dealProduct.Id);

            var stage = SplitStageOf(source);
            var cleanName = (newDealName ?? "").Trim();
            var finalName = cleanName.Length > 0 ? cleanName : $"{source.Name} - {dealProduct.Name}";

            var linked = DealQualification.AddDeal(db, stage, item =>
            {
                item.Name = finalName;
                item.Company = source.Company;
                item.Contact = source.Contact;
                item.Owner = source.Owner ?? UserUtils.ResolveDealOwner(db, current: actor);
                item.Product = dealProduct;
                item.PriceTier = movedTier;
                item.CreatedFromDeal = source;
                item.Tenant = source.Tenant;
                item.Territory = source.Territory;
                item.InquirySource = source.InquirySource;
                item.SourceDetail = source.SourceDetail ?? "";
                item.DealKind = source.DealKind ?? DealKind.NEW_BUSINESS;
                item.Description = "";
                item.ExpectedClosure = source.ExpectedClosure ?? "";
                item.ReasonForLossOrWin = "";
                item.PauseReason = "";
                item.PromptTest = "";
                item.ErpId = "";
            });

            db.SaveChanges();

            foreach (var contact in DealContacts.Of(source))
                if (DealQualification.SameTenant(source.Tenant, contact.Tenant))
                    DealContacts.Add(db, linked, contact);
            foreach (var member in RecordTeam.Of(source))
                RecordTeam.Add(linked, member);

            foreach (var item in itemsToMove)
            {
                var itemProduct = SalesOrders.ProductOf(item);
                if (item.Product == null && itemProduct != null)
                    item.Product = itemProduct;
                item.Deal = linked;
            }

            var movedActivityIds = new HashSet<Guid>(activitiesToMove.Select(a => a.Id));
            foreach (var act in activitiesToMove)
            {
                act.Deal = linked;
                act.ItemProductStep = false;
                if (act.PreviousActivity != null && !movedActivityIds.Contains(act.PreviousActivity.Id))
                {
                    act.PreviousActivity = null;
                    act.WaitingForPreviousActivity = false;
                }
            }

            ClearDanglingPreviousLinks(allActivities, movedActivityIds);

            DealLinks.Link(source, linked);

            db.SaveChangesWithoutEventPropagation();

            DealUtils.DealValueUtils.Recalculate(db, source);
            DealUtils.DealValueUtils.Recalculate(db, linked);
            StageCriteria.CopyCriteriaToSplit(db, source, linked);
            db.SaveChangesWithoutEventPropagation();

            App.Log.Info($"DealSplitMerge.SplitProduct: '{source.Name}' -> '{linked.Name}' (product '{dealProduct.Name}', "
                + $"stage '{stage.Code}', moved {itemsToMove.Count} item(s), {activitiesToMove.Count} activity(ies)).");

            return new SplitResult
            {
                SourceDeal = source,
                NewDeal = linked,
                MovedItems = itemsToMove.Count,
                MovedActivities = activitiesToMove.Count,
            };
        }
    }

    public static MergeResult MergeDeals(AppDatabase db, Deal source, Deal target, AppUser actor)
    {
        if (db == null)
            throw new ArgumentNullException(nameof(db));
        if (source == null || target == null || source.Id == target.Id)
            throw new BusinessException(App.Translations.Deals.MergeRequiresTwoOpenDeals);

        var firstLock = source.Id.CompareTo(target.Id) < 0 ? source : target;
        var secondLock = ReferenceEquals(firstLock, source) ? target : source;

        lock (DealSteps.GateOf(firstLock))
        lock (DealSteps.GateOf(secondLock))
        {
            var sourceStage = db.DealSet
                .Where(d => d.Id == source.Id)
                .Select(d => d.DealStage != null ? d.DealStage.Code : null)
                .FirstOrDefault();
            var targetStage = db.DealSet
                .Where(d => d.Id == target.Id)
                .Select(d => d.DealStage != null ? d.DealStage.Code : null)
                .FirstOrDefault();
            if (!IsOpen(source) || !IsOpen(target)
                || (sourceStage != null && IsClosedStage(sourceStage))
                || (targetStage != null && IsClosedStage(targetStage)))
                throw new BusinessException(App.Translations.Deals.MergeClosedDealNotAllowed);

            if (IsQualifiedIntoInquiry(source, target))
                throw new BusinessException(App.Translations.Deals.MergeQualifiedIntoInquiry);

            var tenant = source.Tenant;
            if (tenant == null)
                throw new BusinessException(App.Translations.Deals.MergeDifferentTenants);
            if (!DealQualification.SameTenant(source.Tenant, target.Tenant))
                throw new BusinessException(App.Translations.Deals.MergeDifferentTenants);

            if (target.Product == null && source.Product != null
                && DealQualification.SameTenant(source.Tenant, source.Product.Tenant))
                target.Product = source.Product;

            var items = db.DealItemSet.Where(i => i.Deal == source).ToList();
            foreach (var item in items)
            {
                var itemProduct = SalesOrders.ProductOf(item);
                if (item.Product == null && itemProduct != null)
                    item.Product = itemProduct;
                item.Deal = target;
            }

            var activities = Scope.OfTenant(db, tenant, db.ActivitySet).Where(a => a.Deal == source).ToList();
            foreach (var act in activities)
            {
                if (act.Product == null && source.Product != null)
                    act.Product = source.Product;
                if (act.Product != null && target.Product != null)
                    act.ItemProductStep = !ProductFamilyUtils.IsSameFamily(target.Product, act.Product);
                act.Deal = target;
            }

            var documents = Scope.OfTenant(db, tenant, db.GeneratedDocumentSet).Where(d => d.Deal == source).ToList();
            foreach (var doc in documents)
                doc.Deal = target;

            var orders = Scope.OfTenant(db, tenant, db.SalesOrderSet).Where(o => o.Deal == source).ToList();
            foreach (var order in orders)
                order.Deal = target;

            var attachments = Scope.OfTenant(db, tenant, db.AttachmentSet).Where(a => a.Deal == source).ToList();
            foreach (var att in attachments)
                att.Deal = target;

            foreach (var booking in Scope.OfTenant(db, tenant, db.BookingSet).Where(b => b.Deal == source).ToList())
                booking.Deal = target;

            foreach (var prop in db.ActivityProposalSet.Where(p => p.Deal == source).ToList())
                prop.Deal = target;

            foreach (var reading in Scope.OfTenant(db, tenant, db.OrderReadingSet).Where(r => r.Deal == source).ToList())
                reading.Deal = target;

            foreach (var erp in Scope.OfTenant(db, tenant, db.ErpLinkSet).Where(e => e.Deal == source).ToList())
                erp.Deal = target;

            StageCriteria.MergeDealCriteria(db, source, target);

            foreach (var emailHist in db.AppUserEmailHistorySet.Where(h => h.ParsedDeal == source).ToList())
            {
                if (emailHist.SourceMailbox != null
                    && !DealQualification.SameTenant(source.Tenant, emailHist.SourceMailbox.Tenant))
                    continue;
                emailHist.ParsedDeal = target;
            }

            foreach (var m in Scope.OfTenant(db, tenant, db.MachineSet).Where(m => m.SaleDeal == source).ToList())
                m.SaleDeal = target;

            var sourceId = source.Id;
            foreach (var m in Scope.OfTenant(db, tenant, db.MachineSet).Where(m => m.ServiceDeals.Any(d => d.Id == sourceId)).ToList())
            {
                var existing = m.ServiceDeals.FirstOrDefault(d => d.Id == sourceId);
                if (existing != null)
                    m.ServiceDeals.Remove(existing);
                if (!m.ServiceDeals.Any(d => d.Id == target.Id))
                    m.ServiceDeals.Add(target);
            }

            foreach (var contact in DealContacts.Of(source))
                if (DealQualification.SameTenant(source.Tenant, contact.Tenant))
                    DealContacts.Add(db, target, contact);

            if (source.Owner != null)
                RecordTeam.Add(target, source.Owner);
            foreach (var member in RecordTeam.Of(source))
                RecordTeam.Add(target, member);

            if (target.Company == null && source.Company != null
                && DealQualification.SameTenant(source.Tenant, source.Company.Tenant))
                target.Company = source.Company;
            if (target.Territory == null && source.Territory != null
                && DealQualification.SameTenant(source.Tenant, source.Territory.Tenant))
                target.Territory = source.Territory;

            if (target.InquirySource == null && source.InquirySource != null
                && DealQualification.SameTenant(source.Tenant, source.InquirySource.Tenant))
            {
                target.InquirySource = source.InquirySource;
                if (string.IsNullOrWhiteSpace(target.SourceDetail))
                    target.SourceDetail = source.SourceDetail ?? "";
            }

            foreach (var tag in (source.Tags ?? Enumerable.Empty<Tag>()).ToList())
                if (tag != null && DealQualification.SameTenant(source.Tenant, tag.Tenant)
                    && !target.Tags.Any(t => t.Id == tag.Id))
                    target.Tags.Add(tag);

            RepointLinksOnMerge(db, tenant, source, target);

            var sourceManualValue = source.Value;
            var previousMerging = mergingDeal;
            mergingDeal = true;
            try
            {
                source.MergedInto = target;
                source.MergedAt = DateTime.Now;
                source.Paused = false;
                source.PausedUntil = null;
                source.PauseReason = "";
                source.DealStage = DealStage._8MERGED;

                db.SaveChangesWithoutEventPropagation();
            }
            finally
            {
                mergingDeal = previousMerging;
            }

            var hasItemsOrOrders = db.DealItemSet.Any(i => i.Deal == target)
                || SalesOrders.OrderedValue(db, target).HasValue;
            if (hasItemsOrOrders)
                DealUtils.DealValueUtils.Recalculate(db, target);
            else
                target.Value = MergeManualValues(target.Value, sourceManualValue);
            db.SaveChangesWithoutEventPropagation();

            if (source.Company != null && source.Company.Id != target.Company?.Id)
                CompanyCountry.OnDealStageChanged(db, source);

            App.Log.Info($"DealSplitMerge.MergeDeals: '{source.Name}' merged into '{target.Name}' "
                + $"(moved {items.Count} item(s), {activities.Count} activity(ies), {documents.Count} document(s), "
                + $"{orders.Count} order(s), {attachments.Count} attachment(s)).");

            return new MergeResult
            {
                SourceDeal = source,
                TargetDeal = target,
                MovedItems = items.Count,
                MovedActivities = activities.Count,
                MovedDocuments = documents.Count,
                MovedOrders = orders.Count,
                MovedAttachments = attachments.Count,
            };
        }
    }

    private static void RepointLinksOnMerge(
        AppDatabase db,
        Tenant tenant,
        Deal source,
        Deal target)
    {
        var sourceId = source.Id;
        var targetId = target.Id;

        var others = new List<Deal>();
        void Collect(Deal d)
        {
            if (d != null && d.Id != sourceId && d.Id != targetId
                && d.DealStage != DealStage._8MERGED
                && DealQualification.SameTenant(source.Tenant, d.Tenant)
                && others.All(x => x.Id != d.Id))
                others.Add(d);
        }

        foreach (var d in (source.RelatedDeals ?? Enumerable.Empty<Deal>()).ToList())
            Collect(d);

        var referencing = Scope.OfTenant(db, tenant, db.DealSet)
            .Where(d => d.RelatedDeals.Any(r => r.Id == sourceId))
            .ToList();
        foreach (var d in referencing)
        {
            Collect(d);
            var link = d.RelatedDeals.FirstOrDefault(r => r.Id == sourceId);
            if (link != null)
                d.RelatedDeals.Remove(link);
        }

        source.RelatedDeals?.Clear();

        var targetSelf = target.RelatedDeals?.FirstOrDefault(r => r.Id == targetId || r.Id == sourceId);
        while (targetSelf != null)
        {
            target.RelatedDeals.Remove(targetSelf);
            targetSelf = target.RelatedDeals.FirstOrDefault(r => r.Id == targetId || r.Id == sourceId);
        }

        foreach (var other in others)
            DealLinks.Link(target, other);

        foreach (var child in Scope.OfTenant(db, tenant, db.DealSet).Where(d => d.CreatedFromDeal == source).ToList())
        {
            if (child.Id == targetId)
                child.CreatedFromDeal = source.CreatedFromDeal != null && source.CreatedFromDeal.Id != targetId
                    ? source.CreatedFromDeal
                    : null;
            else
                child.CreatedFromDeal = target;
        }
    }
}
