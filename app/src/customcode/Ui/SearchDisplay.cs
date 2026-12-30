namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class SearchDisplay
{

    public static string Format(string kind, params string[] parts)
    {
        var items = new List<string>();
        if (!string.IsNullOrWhiteSpace(kind))
            items.Add(Md.B(kind.Trim()));
        if (parts != null)
        {
            foreach (var part in parts)
            {
                if (!string.IsNullOrWhiteSpace(part))
                    items.Add(Md.E(part.Trim()));
            }
        }
        return string.Join(" · ", items);
    }

    public static string ContactTitleText(string name, string surname, string email)
    {
        var full = ((name ?? "") + " " + (surname ?? "")).Trim();
        return full != "" ? full : (email ?? "").Trim();
    }

    private static string Money(decimal value, Currency currency)
        => value.ToString("N0") + (currency == null || string.IsNullOrWhiteSpace(currency.Name) ? "" : " " + currency.Name);

    public static string DealTitle(AppDatabase db, IBusinessContext ctx, Deal deal)
        => deal != null && Scope.CanView(db, ctx, deal) ? deal.Name : App.Translations.Tenancy.NotVisible;

    public static string DealDescription(AppDatabase db, IBusinessContext ctx, Deal deal)
    {
        if (deal == null || !Scope.CanView(db, ctx, deal)) return "";
        return Format(
            App.Translations.SearchUi.Deal,
            deal.Company?.Name,
            StageNames.For(deal.Product, deal.DealStage),
            deal.Value == 0m ? "" : Money(deal.Value, ProductSettings.EffectiveCurrency(deal.Product)),
            deal.Owner?.Name);
    }

    public static string ContactTitle(AppDatabase db, IBusinessContext ctx, Contact contact)
        => contact != null && Scope.CanView(db, ctx, contact)
            ? ContactTitleText(contact.Name, contact.Surname, contact.Email)
            : App.Translations.Tenancy.NotVisible;

    public static string ContactDescription(AppDatabase db, IBusinessContext ctx, Contact contact)
    {
        if (contact == null || !Scope.CanView(db, ctx, contact)) return "";
        return Format(
            App.Translations.SearchUi.Contact,
            contact.Company?.Name,
            contact.Email,
            contact.Phone);
    }

    public static string CompanyTitle(AppDatabase db, IBusinessContext ctx, Company company)
        => company != null && Scope.CanView(db, ctx, company) ? company.Name : App.Translations.Tenancy.NotVisible;

    public static string CompanyDescription(AppDatabase db, IBusinessContext ctx, Company company)
    {
        if (company == null || !Scope.CanView(db, ctx, company)) return "";
        var ico = string.IsNullOrWhiteSpace(company.ICO) ? "" : Texts.Format(App.Translations.ObchodUi.CompanyIco, company.ICO);
        return Format(
            App.Translations.SearchUi.Company,
            ico,
            company.City,
            company.Web);
    }

    public static string OrderTitle(AppDatabase db, IBusinessContext ctx, SalesOrder order)
        => order != null && Scope.CanView(db, ctx, order) ? order.Number : App.Translations.Tenancy.NotVisible;

    public static string OrderDescription(AppDatabase db, IBusinessContext ctx, SalesOrder order)
    {
        if (order == null || !Scope.CanView(db, ctx, order)) return "";
        return Format(
            App.Translations.SearchUi.Order,
            order.Deal?.Company?.Name,
            order.Deal?.Name);
    }

    public static string MachineTitle(AppDatabase db, IBusinessContext ctx, Machine machine)
        => machine != null && Scope.CanView(db, ctx, machine)
            ? MachineUtils.Display(machine.ModelName, machine.SerialNumber)
            : App.Translations.Tenancy.NotVisible;

    public static string MachineDescription(AppDatabase db, IBusinessContext ctx, Machine machine)
    {
        if (machine == null || !Scope.CanView(db, ctx, machine)) return "";
        return Format(
            App.Translations.SearchUi.Machine,
            machine.EndCustomer?.Name ?? machine.Partner?.Name,
            machine.InstallationPlace);
    }
}
