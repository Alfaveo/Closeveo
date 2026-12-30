namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

public static class ErpCatalogueAlign
{
    public sealed class Input { public List<Entry> items { get; set; } = new(); public List<Guid> delete { get; set; } = new(); }
    public sealed class Entry { public Guid id { get; set; } public string name { get; set; } public decimal? price { get; set; } public Guid? erpServiceId { get; set; } }

    public static string Run(AppDatabase db, IBusinessContext ctx, string json)
    {
        var tenant = TenantContext.RequireCurrent(db, ctx);
        Input input;
        try { input = JsonSerializer.Deserialize<Input>(json ?? "") ?? new Input(); }
        catch (JsonException ex) { throw new BusinessException("Invalid JSON: " + ex.Message); }

        bool Ours(PriceItem i) => (i.PriceTier?.Product ?? i.Product)?.Tenant?.Id == tenant.Id;
        PriceItem Load(Guid id) => db.PriceItemSet.FirstOrDefault(i => i.Id == id);
        var items = input.items.Select(e => (Entry: e, Item: Load(e.id))).ToList();
        var deletes = input.delete.Distinct().Select(Load).Where(i => i != null).ToList();
        var bad = items.Where(x => x.Item == null || !Ours(x.Item)).Select(x => x.Entry.id)
            .Concat(deletes.Where(i => !Ours(i)).Select(i => i.Id)).ToList();
        if (bad.Count > 0)
            throw new BusinessException("Unknown or inaccessible items. No changes were made: " + string.Join(", ", bad));
        if (items.Any(x => string.IsNullOrWhiteSpace(x.Entry.name) || x.Entry.price < 0))
            throw new BusinessException("Each item requires a name and a non-negative price. No changes were made.");
        var target = ErpTargets.ForTenant(db, tenant);
        var system = target?.Code;
        if (items.Any(x => x.Entry.erpServiceId != null) && !string.Equals(target?.Adapter, ErpTargets.AdapterFlowErp, StringComparison.OrdinalIgnoreCase))
            throw new BusinessException("Set a FlowERP target for this company before linking services. No changes were made.");

        int renamed = 0, repriced = 0, linked = 0;
        foreach (var (entry, item) in items)
        {
            if (item.Name != entry.name.Trim()) { item.Name = entry.name.Trim(); renamed++; }
            var band = item.PriceItemType?.Code == PriceItemTypeCodes.Band && item.From > 0m;
            if (entry.price is decimal price && (band ? item.From : item.Price) != price)
            {
                if (band) item.From = price; else item.Price = price;
                repriced++;
            }
            if (entry.erpServiceId is Guid service)
            {
                var id = service.ToString();
                var row = ErpLedger.Find(db, system, ErpLedger.KindService, "PI:" + item.Id)
                    ?? db.ErpLinkSet.Add(new ErpLink { ErpSystem = system, Kind = ErpLedger.KindService, LocalId = "PI:" + item.Id, Tenant = ErpLedger.TenantOfSystem(db, system) });
                if (item.ErpId != id || row.ErpId != id) linked++;
                item.ErpId = id;
                row.ErpId = id;
                row.Detail = item.Name;
                row.SyncedAt = DateTime.Now;
                row.LastError = "";
            }
        }

        var deleted = new HashSet<Guid>();
        var kept = new List<PriceItem>();
        foreach (var item in deletes)
        {
            var itemId = item.Id;
            if (db.DealItemSet.Any(d => d.PriceItem.Id == itemId) || db.CustomerPriceSet.Any(c => c.PriceItem.Id == itemId))
                kept.Add(item);
            else
            {
                deleted.Add(itemId);
                db.PriceItemSet.Delete(item);
            }
        }

        var archived = new List<string>();
        var onlyUnwanted = new List<string>();
        var keptIds = kept.Select(i => i.Id).ToHashSet();
        foreach (var tier in db.PriceTierSet.Where(t => !t.Archived).ToList().Where(t => t.Product?.Tenant?.Id == tenant.Id))
        {
            var tierId = tier.Id;
            var left = db.PriceItemSet.Where(i => i.PriceTier.Id == tierId).Select(i => i.Id).ToList().Where(id => !deleted.Contains(id)).ToList();
            var label = $"{tier.Product?.Name} – {tier.Name}";
            if (left.Count == 0) { tier.Archived = true; archived.Add(label); }
            else if (left.All(keptIds.Contains)) onlyUnwanted.Add(label);
        }

        db.SaveChangesWithoutEventPropagation();
        return $"Catalog aligned with FlowERP. Renamed {renamed}, repriced {repriced}, linked {linked}, deleted {deleted.Count}, "
            + $"kept in use {kept.Count}{(kept.Count > 0 ? " (" + string.Join(", ", kept.Select(i => i.Name)) + ")" : "")}, "
            + $"archived tiers {archived.Count}{(archived.Count > 0 ? " (" + string.Join(", ", archived) + ")" : "")}."
            + (onlyUnwanted.Count > 0 ? " Tiers containing only unwanted items still in use: " + string.Join(", ", onlyUnwanted) + "." : "");
    }
}
