namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class ObchodUi
{
    private static string Join(params string[] parts)
        => string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()));

    private static string PersonName(Contact contact)
        => contact == null ? "" : ((contact.Name ?? "") + " " + (contact.Surname ?? "")).Trim();

    private static string Money(decimal value, Currency currency)
        => value.ToString("N0") + (currency == null || string.IsNullOrWhiteSpace(currency.Name) ? "" : " " + currency.Name);

    private static string Date(DateTime? date) => date.HasValue ? date.Value.ToShortDateString() : "";

    public static string DealSubtitle(Deal deal)
    {
        if (deal == null) return "";
        return Join(
            string.IsNullOrWhiteSpace(deal.DealNumber) ? "" : Texts.Format(App.Translations.ObchodUi.DealNumber, deal.DealNumber),
            deal.Company?.Name,
            PersonName(deal.Contact),
            StageNames.For(deal.Product, deal.DealStage),
            deal.Territory?.Name,
            deal.Owner?.Name,
            deal.Value == 0m ? "" : Money(deal.Value, ProductSettings.EffectiveCurrency(deal.Product)));
    }

    private static Activity OverdueStep(AppDatabase db, Deal deal)
    {
        if (db == null || deal == null) return null;
        var now = DateTime.Now;
        return db.ActivitySet
            .Where(a => a.Deal == deal && a.ActivityState == ActivityState.NEW && a.PlannedTo != null && a.PlannedTo < now)
            .OrderBy(a => a.PlannedTo)
            .FirstOrDefault();
    }

    public static string DealStateKind(AppDatabase db, Deal deal)
    {
        if (deal == null) return "";
        if (deal.DealStage == DealStage._8MERGED) return "";
        var closed = deal.DealStage == DealStage._7WON || deal.DealStage == DealStage._9LOST;
        if (closed && HtmlToText(deal.ReasonForLossOrWin) == "") return "";
        if (deal.DealStage == DealStage._7WON) return "won";
        if (deal.DealStage == DealStage._9LOST) return "lost";
        return OverdueStep(db, deal) != null ? "overdue" : "";
    }

    public static string DealStateNote(AppDatabase db, Deal deal)
    {
        var kind = DealStateKind(db, deal);
        var reason = HtmlToText(deal?.ReasonForLossOrWin);
        switch (kind)
        {
            case "won":
                return reason == "" ? App.Translations.ObchodUi.DealWonNoReason : Texts.Format(App.Translations.ObchodUi.DealWon, reason);
            case "lost":
                return reason == "" ? App.Translations.ObchodUi.DealLostNoReason : Texts.Format(App.Translations.ObchodUi.DealLost, reason);
            case "overdue":
                var step = OverdueStep(db, deal);
                return Texts.Format(App.Translations.ObchodUi.DealOverdue, Date(step.PlannedTo), step.Name ?? "");
            default:
                return "";
        }
    }

    private static string HtmlToText(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var text = System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", " ");
        text = System.Net.WebUtility.HtmlDecode(text);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length > 200 ? text.Substring(0, 200).TrimEnd() + "…" : text;
    }

    public static FieldAddon CurrencyAddon(Product product)
    {
        var currency = ProductSettings.EffectiveCurrency(product);
        return currency == null || string.IsNullOrWhiteSpace(currency.Name) ? FieldAddon.None : FieldAddon.OfString(currency.Name);
    }

    public static FieldAddon DealItemCurrencyAddon(DealItem item) => CurrencyAddon(item?.Deal?.Product);

    public static FieldAddon CurrencyAddonOf(Currency currency)
        => currency == null || currency == Currency.INHERIT || string.IsNullOrWhiteSpace(currency.Name) ? FieldAddon.None : FieldAddon.OfString(currency.Name);

    public static Currency DefaultCurrency(AppDatabase db, IBusinessContext ctx)
    {
        var code = TenantContext.ForNew(db, ctx)?.DefaultCurrency;
        if (string.IsNullOrWhiteSpace(code)) return null;
        return Currency.AllEntries.FirstOrDefault(c => c != Currency.INHERIT && string.Equals(c.Code, code.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public static bool DealHasErp(AppDatabase db, Deal deal)
    {
        if (db == null || deal == null) return false;
        try { return ErpTargets.ForDealTab(db, deal).Count > 0; }
        catch (Exception) { return true; }
    }

    public static string InquiryNote(Deal deal)
    {
        if (deal == null) return "";
        var received = deal.DateCreated.Year >= 2000 ? deal.DateCreated.ToString("d. M. yyyy") : "";
        var srcName = (deal.InquirySource?.Name ?? "").Trim();
        var srcDetail = (deal.SourceDetail ?? "").Trim();
        var source = srcName.Length > 0 && srcDetail.Length > 0 ? $"{srcName} ({srcDetail})"
            : srcName.Length > 0 ? srcName : srcDetail;
        if (received.Length == 0)
            return source.Length > 0
                ? Texts.Format(App.Translations.ObchodUi.InquiryBannerSourceNoDate, source)
                : App.Translations.ObchodUi.InquiryBannerNoDate;
        return source.Length > 0
            ? Texts.Format(App.Translations.ObchodUi.InquiryBannerSource, received, source)
            : Texts.Format(App.Translations.ObchodUi.InquiryBanner, received);
    }

    public static string CompanySubtitle(AppDatabase db, IBusinessContext ctx, Company company)
    {
        if (company == null) return "";
        var open = db == null ? 0 : Scope.Deals(db.DealSet, db, ctx)
            .Count(d => d.Company == company && d.DealStage != DealStage._7WON && d.DealStage != DealStage._9LOST && d.DealStage != DealStage._8MERGED && d.DealStage != DealStage._0NONE);
        var inquiries = db == null ? 0 : Scope.Deals(db.DealSet, db, ctx)
            .Count(d => d.Company == company && d.DealStage == DealStage._0NONE);
        return Join(
            string.IsNullOrWhiteSpace(company.ICO) ? "" : Texts.Format(App.Translations.ObchodUi.CompanyIco, company.ICO),
            company.City,
            company.Customer ? App.Translations.ObchodUi.CompanyCustomer : "",
            open == 0 ? "" : Texts.Format(App.Translations.ObchodUi.CompanyOpenDeals, open),
            inquiries == 0 ? "" : Texts.Format(App.Translations.ObchodUi.CompanyInquiries, inquiries));
    }

    public static string ContactSubtitle(Contact contact)
    {
        if (contact == null) return "";
        var text = Join(contact.Company?.Name, contact.Role);
        return text == "" ? App.Translations.Contacts.ContactSubtitle : text;
    }

    public static string EstablishmentSubtitle(Establishment establishment)
    {
        if (establishment == null) return "";
        return Join(
            establishment.Company?.Name,
            establishment.Type,
            string.IsNullOrWhiteSpace(establishment.ErpId) ? "" : Texts.Format(App.Translations.ObchodUi.ErpId, establishment.ErpId),
            establishment.Closed ? App.Translations.ObchodUi.Closed : "");
    }

    public static string DealItemSubtitle(DealItem item)
    {
        if (item == null) return "";
        var currency = ProductSettings.EffectiveCurrency(item.Deal?.Product);
        var price = item.Count > 1 ? item.Count + " × " + Money(item.Price, currency) : Money(item.Price, currency);
        return Join(
            item.Deal?.Name,
            price,
            item.Recurring ? Billing(item.BillingMonths) : "",
            string.IsNullOrWhiteSpace(item.ErpId) ? "" : Texts.Format(App.Translations.ObchodUi.ErpId, item.ErpId));
    }

    private static string Billing(long months)
        => months <= 1 ? App.Translations.ObchodUi.BillingMonthly : Texts.Format(App.Translations.ObchodUi.BillingEveryMonths, months);

    public static string SalesTargetSubtitle(SalesTarget target)
    {
        if (target == null) return "";
        var period = target.PeriodFrom.HasValue || target.PeriodTo.HasValue ? Date(target.PeriodFrom) + "–" + Date(target.PeriodTo) : "";
        return Join(period, target.Product?.Name, target.Owner?.Name);
    }

    public static string DealStageLogSubtitle(DealStageLog log)
    {
        if (log == null) return "";
        return Join((log.FromStage?.Name ?? "-") + " → " + (log.ToStage?.Name ?? "-"), Date(log.DateCreated), log.UserCreated?.Name);
    }

    public static DateTime MonthStart() => new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);

    public static DateTime QuarterEnd()
    {
        var today = DateTime.Today;
        var quarterEndMonth = ((today.Month - 1) / 3 + 1) * 3;
        return new DateTime(today.Year, quarterEndMonth, DateTime.DaysInMonth(today.Year, quarterEndMonth));
    }

    public static string PipelineSubtitle(AppDatabase db, IBusinessContext ctx)
    {
        if (db == null) return "";
        var open = Scope.Deals(db.DealSet, db, ctx)
            .Where(d => d.DealStage != DealStage._7WON && d.DealStage != DealStage._9LOST && d.DealStage != DealStage._8MERGED && d.DealStage != DealStage._0NONE)
            .ToList();
        if (open.Count == 0) return "";
        var sums = open
            .Where(d => d.Value != 0m)
            .GroupBy(d => ProductSettings.EffectiveCurrency(d.Product))
            .Select(g => Money(g.Sum(d => d.Value), g.Key))
            .ToList();
        var count = Texts.Format(App.Translations.ObchodUi.PipelineOpen, open.Count);
        return sums.Count == 0 ? count : Join(count, Texts.Format(App.Translations.ObchodUi.PipelineValue, string.Join(" + ", sums)));
    }

    public static string KanbanLabel(Deal deal)
    {
        if (deal == null) return "";
        var text = deal.Name + (deal.Product != null ? " / " + deal.Product.Name : "");
        return deal.Value == 0m ? text : text + " [" + Money(deal.Value, ProductSettings.EffectiveCurrency(deal.Product)) + "]";
    }

    public static string KanbanDescription(Deal deal)
    {
        if (deal == null) return "";
        var text = " \n\n";
        if (deal.Contact != null)
            text += $"[{PersonName(deal.Contact)}]({App.Urls.Pages.Contact_detail.Generate(deal.Contact)}) \n\n";
        var steps = (deal.Activities ?? Enumerable.Empty<Activity>())
            .Where(x => (x.ActivityState == ActivityState.NEW || x.ActivityState == ActivityState.AI) && x.StepVisibility == StepVisibility.BUSINESS)
            .ToList();
        if (steps.Count > 0)
            text += App.Translations.ObchodUi.KanbanSteps + " \n\n"
                + string.Join(", \n\n", steps.Select(m => $"[{m.Name} {StepTime(m.PlannedTo)}]({App.Urls.Pages.Activity_detail.Generate(m)})"));
        if (deal.Paused)
            text += DealPause.Note(deal) + " \n\n";
        if (deal.DealStage == DealStage._9LOST || deal.DealStage == DealStage._7WON)
            text += $"{App.Translations.ObchodUi.KanbanResult} \n\n {HtmlToText(deal.ReasonForLossOrWin)}";
        return text;
    }

    private static string StepTime(DateTime? at)
        => at.HasValue ? at.Value.ToShortDateString() + " " + at.Value.ToShortTimeString() : "";
}
