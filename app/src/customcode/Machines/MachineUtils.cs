namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class MachineUtils
{

    public static bool Enabled(AppDatabase db, IBusinessContext ctx)
    {
        if (db == null) return false;
        var tenant = TenantContext.Current(db, ctx);
        return tenant != null && tenant.MachinesEnabled;
    }

    public static bool EnabledFor(AppDatabase db, Tenant tenant)
    {
        return tenant != null && tenant.MachinesEnabled;
    }

    public static string Display(string model, string serial)
    {
        model = (model ?? "").Trim();
        serial = (serial ?? "").Trim();
        if (model == "" && serial == "") return "-";
        if (serial == "") return model;
        var sn = Texts.Format(App.Translations.Machines.SerialShort, serial);
        return model == "" ? sn : model + " · " + sn;
    }

    public enum Warranty { Unknown, Valid, EndsSoon, Expired }

    public const int WarrantyEndsSoonDays = 60;

    public static Warranty WarrantyState(DateTime? until, DateTime today)
    {
        if (!until.HasValue) return Warranty.Unknown;
        var end = until.Value.Date;
        if (end < today.Date) return Warranty.Expired;
        if ((end - today.Date).TotalDays <= WarrantyEndsSoonDays) return Warranty.EndsSoon;
        return Warranty.Valid;
    }

    public static string WarrantyText(DateTime? until, DateTime today)
    {
        switch (WarrantyState(until, today))
        {
            case Warranty.Expired: return Texts.Format(App.Translations.Machines.WarrantyExpired, until.Value.ToShortDateString());
            case Warranty.EndsSoon: return Texts.Format(App.Translations.Machines.WarrantyEndsSoon, until.Value.ToShortDateString());
            case Warranty.Valid: return Texts.Format(App.Translations.Machines.WarrantyValid, until.Value.ToShortDateString());
            default: return App.Translations.Machines.WarrantyUnknown;
        }
    }

    public static string Subtitle(Machine machine, DateTime today)
    {
        if (machine == null) return "";
        var parts = new List<string> { WarrantyText(machine.WarrantyUntil, today) };
        if (machine.Partner != null) parts.Add(machine.Partner.Name);
        if (machine.EndCustomer != null) parts.Add(machine.EndCustomer.Name);
        return string.Join(" · ", parts);
    }

    public static string ModelNameOf(string typed, string priceItemName)
        => string.IsNullOrWhiteSpace(typed) ? (priceItemName ?? "").Trim() : typed.Trim();

    public static IQueryable<Machine> OfCompany(AppDatabase db, IBusinessContext ctx, Company company)
    {
        if (company == null) return Scope.Machines(db.MachineSet, db, ctx).Where(x => false);
        return Scope.Machines(db.MachineSet, db, ctx).Where(m => m.Partner == company || m.EndCustomer == company);
    }

    public static string RelationTo(bool soldByThisDeal)
        => soldByThisDeal ? App.Translations.Machines.RelationSold : App.Translations.Machines.RelationService;

    public static IQueryable<Machine> OfDeal(AppDatabase db, IBusinessContext ctx, Deal deal)
    {
        if (deal == null) return Scope.Machines(db.MachineSet, db, ctx).Where(x => false);
        return Scope.Machines(db.MachineSet, db, ctx).Where(m => m.SaleDeal == deal || m.ServiceDeals.Any(d => d == deal));
    }
}
