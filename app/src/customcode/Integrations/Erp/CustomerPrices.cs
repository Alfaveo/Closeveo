namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

public static class CustomerPrices
{

    public static void Mirror(AppDatabase db, string system, ErpLink listRow, ErpPriceListState state, ErpPull.Report report)
    {
        var key = ErpMapper.ParseCustomerPriceListKey(listRow?.LocalId);
        if (key == null)
            return;
        var companyId = key.Value.CompanyId;
        var company = listRow.Company ?? db.CompanySet.FirstOrDefault(c => c.Id == companyId);
        if (company == null)
            return;
        var currency = string.IsNullOrWhiteSpace(listRow.Code) ? key.Value.Currency : listRow.Code.Trim().ToUpperInvariant();
        var listId = state.Id;
        var existing = db.CustomerPriceSet.Where(p => p.ErpSystem == system && p.ErpPriceListId == listId).ToList();
        var now = DateTime.Now;
        int added = 0, repriced = 0, removed = 0;

        foreach (var row in state.Rows.Where(r => !string.IsNullOrEmpty(r.ServiceId)).GroupBy(r => r.ServiceId).Select(g => g.Last()))
        {
            var service = ErpLedger.FindByErpId(db, system, ErpLedger.KindService, row.ServiceId);
            var priceItem = PriceItemOf(db, service?.LocalId);
            var name = !string.IsNullOrWhiteSpace(priceItem?.Name) ? priceItem.Name.Trim() : !string.IsNullOrWhiteSpace(row.Name) ? row.Name.Trim() : (service?.Detail ?? "").Trim();
            var price = existing.FirstOrDefault(p => p.ErpServiceId == row.ServiceId);
            if (price == null)
            {
                price = db.CustomerPriceSet.Add(new CustomerPrice
                {
                    ErpSystem = system,
                    ErpPriceListId = listId,
                    ErpServiceId = row.ServiceId,
                    Company = company,
                    Currency = currency,
                    ServiceKey = service?.LocalId ?? "",
                    ServiceName = name,
                    PriceItem = priceItem,
                    Price = row.Price,
                    PriceListName = state.Name ?? "",
                    PulledAt = now,
                });
                existing.Add(price);
                added++;
                continue;
            }
            if (price.Price != row.Price)
                repriced++;
            price.Price = row.Price;
            price.ServiceName = name;
            price.ServiceKey = service?.LocalId ?? price.ServiceKey ?? "";
            price.PriceItem = priceItem ?? price.PriceItem;
            price.Company = company;
            price.Currency = currency;
            price.PriceListName = state.Name ?? "";
            price.PulledAt = now;
        }

        var kept = new HashSet<string>(state.Rows.Select(r => r.ServiceId ?? ""), StringComparer.Ordinal);
        foreach (var gone in existing.Where(p => !kept.Contains(p.ErpServiceId ?? "")).ToList())
        {
            db.CustomerPriceSet.Delete(gone);
            removed++;
        }
        db.SaveChangesWithoutEventPropagation();
        if (added + repriced + removed > 0)
            report?.Changes.Add(Texts.Format(App.Translations.Integrations.PricesAgreedOf, company.Name, currency) + " " + string.Join(", ", new[]
            {
                added > 0 ? Texts.Format(App.Translations.Integrations.PricesNew, added) : null,
                repriced > 0 ? Texts.Format(App.Translations.Integrations.PricesChanged, repriced) : null,
                removed > 0 ? Texts.Format(App.Translations.Integrations.PricesRemoved, removed) : null,
            }.Where(s => s != null)));
    }

    private static PriceItem PriceItemOf(AppDatabase db, string serviceKey)
    {
        if (serviceKey == null || !serviceKey.StartsWith("PI:", StringComparison.Ordinal) || !Guid.TryParse(serviceKey.Substring(3), out var id))
            return null;
        return db.PriceItemSet.FirstOrDefault(i => i.Id == id);
    }

    public static string CurrencyOf(Deal deal) => (ProductSettings.CurrencyCode(deal?.Product) ?? "").Trim().ToUpperInvariant();

    public static List<CustomerPrice> OfDeal(AppDatabase db, Deal deal)
    {
        var company = deal?.Company;
        if (company == null)
            return new List<CustomerPrice>();
        var currency = CurrencyOf(deal);
        return db.CustomerPriceSet.Where(p => p.Company == company).ToList()
            .Where(p => currency.Length == 0 || string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.PulledAt ?? DateTime.MinValue).ToList();
    }

    public static CustomerPrice For(IEnumerable<CustomerPrice> prices, DealItem item)
    {
        if (item == null)
            return null;
        var list = (prices ?? Enumerable.Empty<CustomerPrice>()).ToList();
        if (item.PriceItem != null)
        {
            var byItem = list.FirstOrDefault(p => p.PriceItem != null && p.PriceItem.Id == item.PriceItem.Id);
            if (byItem != null)
                return byItem;
        }
        var name = (item.Name ?? "").Trim();
        return name.Length == 0 ? null : list.FirstOrDefault(p => string.Equals((p.ServiceName ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase));
    }

    public static string Text(AppDatabase db, DealItem item)
    {
        var price = For(OfDeal(db, item?.Deal), item);
        return price == null ? "" : price.Price.ToString("#,##0.##", CultureInfo.InvariantCulture);
    }

    public static string Use(AppDatabase db, Deal deal)
    {
        if (deal == null)
            throw new BusinessException(App.Translations.Integrations.ThereDeal);
        if (deal.Company == null)
            throw new BusinessException(App.Translations.Integrations.DealHasCompanyAgreedPrices);
        var prices = OfDeal(db, deal);
        if (prices.Count == 0)
            return Texts.Format(App.Translations.Integrations.PricesNoneYet, deal.Company.Name, CurrencyOf(deal).Length > 0 ? CurrencyOf(deal) : App.Translations.Integrations.PricesThisCurrency);
        var changed = new List<string>();
        foreach (var item in db.DealItemSet.Where(i => i.Deal == deal).ToList())
        {
            var price = For(prices, item);
            if (price == null || UnitOf(item) == price.Price)
                continue;
            if (item.PriceItemType?.Code == PriceItemTypeCodes.Band && item.From > 0m)
                item.From = price.Price;
            else
                item.Price = price.Price;
            changed.Add($"{item.Name} {price.Price.ToString("#,##0.##", CultureInfo.InvariantCulture)}");
        }
        if (changed.Count == 0)
            return App.Translations.Integrations.PricesAllAgreed;
        DealUtils.DealValueUtils.Recalculate(db, deal);
        db.SaveChanges();
        return Texts.Format(App.Translations.Integrations.PricesUsed, changed.Count, string.Join(", ", changed));
    }

    private static decimal UnitOf(DealItem item) => item.PriceItemType?.Code == PriceItemTypeCodes.Band && item.From > 0m ? item.From : item.Price;
}
