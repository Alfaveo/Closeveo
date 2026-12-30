namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class DealProductRule
{

    public static ProductPlacement RuleOf(Product product)
        => ProductFamilyUtils.Root(product)?.OtherProcessProduct ?? ProductPlacement.LINKED_DEAL;

    public static bool IsOtherProcess(Deal deal, Product product)
        => IsOtherProcess(deal?.Product, product);

    public static bool IsOtherProcess(Product dealProduct, Product product)
        => dealProduct != null && product != null && !ProductFamilyUtils.IsSameFamily(dealProduct, product);

    public static ProductPlacement PlacementOf(Deal deal, Product product)
        => PlacementOf(deal?.Product, product);

    public static ProductPlacement PlacementOf(Product dealProduct, Product product)
        => IsOtherProcess(dealProduct, product) ? RuleOf(dealProduct) : ProductPlacement.ITEM;

    public static bool IsLinkedDeal(Deal deal, Product product)
        => PlacementOf(deal, product) == ProductPlacement.LINKED_DEAL;

    public static Product ProductOfNewItem(PriceItem row, PriceTier tier)
        => row?.Product ?? row?.PriceTier?.Product ?? tier?.Product;

    public static bool AddsOtherProcess(Deal deal, PriceItem row, PriceTier tier)
        => IsOtherProcess(deal, ProductOfNewItem(row, tier));

    public static bool OffersLinkedDeal(Deal deal, PriceItem row, PriceTier tier, bool asDefault)
    {
        if (deal == null || DealSplitMerge.IsMerged(deal) || DealQualification.IsInquiry(deal) || !AddsOtherProcess(deal, row, tier))
            return false;
        return IsLinkedDeal(deal, ProductOfNewItem(row, tier)) == asDefault;
    }

    public static string NewItemNote(Deal deal, PriceItem row, PriceTier tier)
    {
        var product = ProductOfNewItem(row, tier);
        if (!IsOtherProcess(deal, product))
            return "";

        var name = DealGroup.Plain(product.Name);
        var theirs = DealGroup.Plain(ProductFamilyUtils.Root(product)?.Name ?? product.Name);
        var ours = DealGroup.Plain(ProductFamilyUtils.Root(deal.Product)?.Name ?? deal.Product.Name);
        if (DealQualification.IsInquiry(deal))
            return Texts.Format(App.Translations.Deals.OtherProcessOnInquiry, name, theirs, ours);

        return IsLinkedDeal(deal, product)
            ? Texts.Format(App.Translations.Deals.OtherProcessLinkedDeal, name, theirs, ours)
            : Texts.Format(App.Translations.Deals.OtherProcessItem, name, theirs, ours);
    }

    private static bool MayUse(AppDatabase db, IBusinessContext ctx, Deal deal, PriceItem row, PriceTier tier)
        => db != null && Scope.CanUse(db, ctx, deal, row, tier, ProductOfNewItem(row, tier))
            && (deal == null || Scope.CanViewDeal(db, ctx, deal));

    public static bool AddsOtherProcess(AppDatabase db, IBusinessContext ctx, Deal deal, PriceItem row, PriceTier tier)
        => MayUse(db, ctx, deal, row, tier) && AddsOtherProcess(deal, row, tier);

    public static bool OffersLinkedDeal(AppDatabase db, IBusinessContext ctx, Deal deal, PriceItem row, PriceTier tier, bool asDefault)
        => MayUse(db, ctx, deal, row, tier)
            && !ProductFamilyUtils.HasChildren(db, ProductOfNewItem(row, tier))
            && OffersLinkedDeal(deal, row, tier, asDefault);

    public static string NewItemNote(AppDatabase db, IBusinessContext ctx, Deal deal, PriceItem row, PriceTier tier)
        => MayUse(db, ctx, deal, row, tier) ? NewItemNote(deal, row, tier) : "";

    public static bool IsProcessRoot(Product product) => product != null && product.ParentProduct == null;
}
