namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

public partial class SalesOrder : ITenantOwned { }

public static class SalesOrders
{

    public static bool Enabled(AppDatabase db, IBusinessContext ctx)
    {
        if (db == null) return false;
        var tenant = TenantContext.Current(db, ctx);
        return tenant != null && tenant.OrdersEnabled;
    }

    public static bool EnabledFor(AppDatabase db, Tenant tenant)
    {
        return tenant != null && tenant.OrdersEnabled;
    }

    public static bool CanAddTo(Deal deal) => deal != null && deal.DealStage == DealStage._7WON;

    public static Product ProductOf(DealItem item)
        => item?.Product ?? DerivedProductOf(item);

    public static Product DerivedProductOf(DealItem item)
        => PriceListProductOf(item) ?? item?.Deal?.Product;

    public static Product PriceListProductOf(DealItem item)
        => item?.PriceItem?.Product ?? item?.PriceItem?.PriceTier?.Product;

    public static bool IsPhysical(Product product) => product?.ProductType == ProductType.PHYSICAL;

    public static decimal? OrderedValue(AppDatabase db, Deal deal)
    {
        if (db == null || deal == null || !EnabledFor(db, deal.Tenant)) return null;
        var lines = db.SalesOrderLineSet.Where(l => l.SalesOrder.Deal == deal).ToList();
        if (lines.Count == 0) return null;
        return lines.Sum(l => l.Price * l.Count);
    }

    public static decimal Total(SalesOrder order)
        => (order?.Lines ?? new List<SalesOrderLine>()).Sum(l => l.Price * l.Count);

    public static string Subtitle(SalesOrder o)
    {
        if (o == null) return "";
        var currency = ProductSettings.EffectiveCurrency(o.Deal?.Product)?.Code ?? "";
        return string.Join(" · ", new[] { o.Deal?.Company?.Name, o.OrderDate.ToString("d. M. yyyy"), o.EndCustomer?.Name,
                (Total(o).ToString("N0", CultureInfo.GetCultureInfo("en-US")) + " " + currency).Trim(), o.Source?.Name }
            .Where(x => !string.IsNullOrWhiteSpace(x)));
    }

    public static string NextNumber(AppDatabase db, Tenant tenant, DateTime date, OrderKind kind = null)
    {
        var prefix = (kind == OrderKind.SERVICE ? "SRV-" : "OBJ-") + date.Year + "-";
        var tid = tenant?.Id;
        var used = db.SalesOrderSet.Where(o => o.Number.StartsWith(prefix)).ToList()
            .Where(o => tid == null || o.Tenant?.Id == tid)
            .Select(o => int.TryParse(o.Number.Substring(prefix.Length), out var n) ? n : 0)
            .DefaultIfEmpty(0).Max();
        return prefix + (used + 1).ToString("0000", CultureInfo.InvariantCulture);
    }

    public static SalesOrder Create(AppDatabase db, Deal deal, OrderKind kind, DateTime? date, Company endCustomer,
        Territory territory, Machine servicedUnit, string note, OrderSource source = null, string externalId = null,
        bool save = true)
    {
        if (!CanAddTo(deal))
            throw new BusinessException(App.Translations.SalesOrders.OnlyWonDeal);
        var day = (date ?? DateTime.Today).Date;
        var order = db.SalesOrderSet.Add(new SalesOrder
        {
            Deal = deal,
            Kind = kind ?? OrderKind.ORDER,
            Source = source ?? OrderSource.MANUAL,
            OrderDate = day,
            Number = NextNumber(db, deal.Tenant, day, kind ?? OrderKind.ORDER),
            EndCustomer = endCustomer ?? servicedUnit?.EndCustomer,
            Territory = territory ?? deal.Territory,
            ServicedUnit = servicedUnit,
            Note = note ?? "",
            ExternalId = externalId ?? "",
            Reading = "",
            Tenant = deal.Tenant,
        });
        if (save)
            db.SaveChanges();
        return order;
    }

    public static SalesOrderLine AddLine(AppDatabase db, SalesOrder order, DealItem item, decimal count, decimal? price = null, string name = null, string unit = null)
    {
        var line = db.SalesOrderLineSet.Add(new SalesOrderLine
        {
            SalesOrder = order,
            DealItem = item,
            Product = ProductOf(item),
            Name = item?.Name ?? name ?? "",
            Count = count > 0 ? count : 1m,
            Price = price ?? item?.Price ?? 0m,
            Unit = unit ?? item?.Unit ?? "",
        });
        return line;
    }

    public static bool PriceDiffers(SalesOrderLine line)
        => line?.DealItem != null && line.Price != line.DealItem.Price;

    public static string AgreedPriceNote(SalesOrderLine line)
        => line?.DealItem == null ? "" : Texts.Format(App.Translations.SalesOrders.AgreedPrice,
            line.DealItem.Price.ToString("N2", CultureInfo.CurrentCulture));

    public static SalesOrder FromAi(AppDatabase db, Deal deal, OrderKind kind, Attachment document, string pastedText,
        DateTime? date, Company endCustomer, Territory territory, Machine servicedUnit, string note)
    {
        if (!CanAddTo(deal))
            throw new BusinessException(App.Translations.SalesOrders.OnlyWonDeal);
        string text = pastedText;
        if (document != null)
        {
            if (!DocumentReader.CanRead(document.Name))
                throw new BusinessException(DocumentReader.UnreadableReason(document.Name) ?? App.Translations.OrderRead.CannotRead);
            text = DocumentReader.Text(db, document, deal.Product);
        }
        if (string.IsNullOrWhiteSpace(text))
            throw new BusinessException(App.Translations.OrderRead.CannotRead);

        var offer = OrderReadingUtils.OfferOf(deal);
        var lines = OrderReadingUtils.Extract(db, deal, offer, text);
        var order = Create(db, deal, kind, date, endCustomer, territory, servicedUnit, note);
        order.Source = OrderSource.AI;
        order.Attachment = document;
        order.Reading = OrderReadingUtils.Markdown(OrderReadingUtils.Compare(lines, offer));

        var items = db.DealItemSet.Where(i => i.Deal == deal).ToList();
        foreach (var l in lines)
        {
            var item = Match(items, l);
            var count = l.Quantity <= 0 ? 1m : l.Quantity;
            AddLine(db, order, item, count, item != null ? item.Price : l.UnitPrice ?? 0m, l.Name);
        }
        db.SaveChanges();
        return order;
    }

    public static DealItem Match(IEnumerable<DealItem> items, OrderReadingUtils.Line line)
    {
        var list = (items ?? Enumerable.Empty<DealItem>()).ToList();
        var offered = OrderReadingUtils.Key(line.Offered);
        if (offered.Length > 0)
        {
            var exact = list.FirstOrDefault(i => OrderReadingUtils.Key(i.Name) == offered);
            if (exact != null) return exact;
        }
        var key = OrderReadingUtils.Key(line.Name);
        return list
            .Select(i => (Item: i, Key: OrderReadingUtils.Key(i.Name)))
            .Where(x => x.Key.Length > 0 && (key == x.Key || key.StartsWith(x.Key + " ") || key.Contains(" " + x.Key + " ") || key.EndsWith(" " + x.Key)))
            .OrderByDescending(x => x.Key.Length)
            .Select(x => x.Item)
            .FirstOrDefault();
    }

    public const int MaxUnitsPerOrder = 500;

    public static int SyncUnits(AppDatabase db, SalesOrder order)
    {
        if (order == null || order.Kind != OrderKind.ORDER || order.Deal == null) return 0;
        if (!MachineUtils.EnabledFor(db, order.Tenant ?? order.Deal.Tenant)) return 0;
        var units = db.MachineSet.Where(m => m.SalesOrder == order).ToList();
        var added = 0;
        var capped = false;

        foreach (var g in db.SalesOrderLineSet.Where(l => l.SalesOrder == order).ToList().Where(l => IsPhysical(l.Product))
                     .GroupBy(l => l.DealItem?.PriceItem?.Id.ToString() ?? "name:" + (l.Name ?? "")))
        {
            var line = g.First();
            var model = line.DealItem?.PriceItem;

            var requested = Math.Floor(g.Sum(l => Math.Max(0m, l.Count)));
            var budget = Math.Max(0, MaxUnitsPerOrder - units.Count - added);
            var have = units.Count(m => (model != null && m.Model != null && m.Model.Id == model.Id) || (model == null && m.ModelName == line.Name));
            var missing = requested > have ? requested - have : 0m;
            if (missing > budget)
                capped = true;
            var toAdd = (int)Math.Min(missing, budget);
            for (var k = 0; k < toAdd; k++)
            {
                db.MachineSet.Add(new Machine
                {
                    SerialNumber = "",
                    ModelName = line.Name ?? "",
                    Model = model,
                    InstallationPlace = PlaceOf(order),
                    InstalledOn = order.OrderDate,
                    Note = "",
                    Partner = order.Deal.Company,
                    EndCustomer = order.EndCustomer,
                    SaleDeal = order.Deal,
                    SalesOrder = order,
                    Tenant = order.Tenant ?? order.Deal.Tenant,
                });
                added++;
            }
        }
        if (capped)
            App.Log.Warning($"SalesOrders.SyncUnits: order '{order.Number}' exceeded the cap of {MaxUnitsPerOrder} delivered units per order.");
        foreach (var m in units)
        {
            if (m.EndCustomer == null && order.EndCustomer != null) m.EndCustomer = order.EndCustomer;
            if (string.IsNullOrWhiteSpace(m.InstallationPlace)) m.InstallationPlace = PlaceOf(order);
        }
        db.SaveChanges();
        return added;
    }

    private static string PlaceOf(SalesOrder order)
        => string.Join(", ", new[] { order.EndCustomer?.Name, order.EndCustomer?.City, order.Territory?.Name }
            .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct());
}

public static class DealProducts
{
    public static List<Product> Of(AppDatabase db, Deal deal)
    {
        if (deal == null) return new List<Product>();
        var list = new List<Product>();
        if (deal.Product != null) list.Add(deal.Product);
        foreach (var item in db.DealItemSet.Where(i => i.Deal == deal).ToList())
        {
            var p = SalesOrders.ProductOf(item);
            if (p != null && list.All(x => x.Id != p.Id)) list.Add(p);
        }
        return list;
    }

    public static decimal ValueOf(AppDatabase db, Deal deal, Product product)
        => product == null || deal == null ? 0m : db.DealItemSet.Where(i => i.Deal == deal).ToList()
            .Where(i => SalesOrders.ProductOf(i)?.Id == product.Id)
            .Sum(DealUtils.DealValueUtils.AnnualValue);

    public static string ProcessName(AppDatabase db, Deal deal, Guid productId)
        => ProductFamilyUtils.Root(Of(db, deal).FirstOrDefault(p => p.Id == productId))?.Name ?? "";

    public static bool Stamp(DealItem item)
    {
        if (item == null) return false;
        var product = SalesOrders.DerivedProductOf(item);
        if (product == null || SameProduct(item.Product, product)) return false;
        item.Product = product;
        return true;
    }

    public static int FollowMainProduct(IEnumerable<DealItem> items, Product main)
    {
        if (main == null) return 0;
        var changed = 0;
        foreach (var item in (items ?? Enumerable.Empty<DealItem>()).Where(i => i != null && i.PriceItem == null))
        {
            if (SameProduct(item.Product, main)) continue;
            item.Product = main;
            changed++;
        }
        return changed;
    }

    public static int FollowMainProduct(AppDatabase db, Deal deal)
    {
        if (db == null || deal?.Product == null) return 0;
        var changed = FollowMainProduct(db.DealItemSet.Where(i => i.Deal == deal && i.PriceItem == null).ToList(), deal.Product);
        if (changed > 0)
            db.SaveChangesWithoutEventPropagation();
        return changed;
    }

    public readonly struct ItemValue<TKey>
    {
        public readonly TKey Product;
        public readonly decimal Value;
        public ItemValue(TKey product, decimal value) { Product = product; Value = value; }
    }

    public static List<ItemValue<TKey>> Split<TKey>(decimal value, TKey main, IEnumerable<ItemValue<TKey>> items)
    {
        var keys = EqualityComparer<TKey>.Default;
        var products = new List<TKey> { main };
        var worth = new List<decimal> { 0m };
        foreach (var item in items ?? Enumerable.Empty<ItemValue<TKey>>())
        {
            var key = item.Product == null ? main : item.Product;
            var at = products.FindIndex(p => keys.Equals(p, key));
            if (at < 0)
            {
                products.Add(key);
                worth.Add(0m);
                at = products.Count - 1;
            }
            worth[at] += item.Value;
        }

        var total = worth.Sum();
        var whole = new List<ItemValue<TKey>> { new ItemValue<TKey>(main, value) };
        if (products.Count == 1 || total <= 0m)
            return whole;

        var parts = worth.ToArray();
        if (total != value)
        {
            for (var i = 0; i < parts.Length; i++)
                parts[i] = Math.Round(value * worth[i] / total, 2);

            var keeper = worth[0] != 0m ? 0 : worth.FindIndex(w => w != 0m);
            parts[keeper] += value - parts.Sum();
        }

        var result = new List<ItemValue<TKey>>();
        for (var i = 0; i < parts.Length; i++)
            if (parts[i] != 0m)
                result.Add(new ItemValue<TKey>(products[i], parts[i]));
        return result.Count == 0 ? whole : result;
    }

    private static bool SameProduct(Product a, Product b)
        => ReferenceEquals(a, b) || (a != null && b != null && a.Id != Guid.Empty && a.Id == b.Id);
}
