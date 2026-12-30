namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;

public static class ErpHtml
{
    private const string Style =
        "<style>.erp{font-size:13px;line-height:1.45}.erp h3{margin:14px 0 4px;font-size:15px}.erp h4{margin:12px 0 6px;font-size:14px}.erp table{border-collapse:collapse;width:100%;margin-bottom:6px}"
        + ".erp th,.erp td{border-bottom:1px solid rgba(128,128,128,.25);padding:4px 8px;text-align:left;vertical-align:top}"
        + ".erp th{font-weight:600;opacity:.75}.erp .muted{opacity:.65}.erp .bad{color:#c62828}.erp .ok{color:#2e7d32}.erp .section{margin-bottom:10px;padding-bottom:4px}</style>";

    public static string ForDeal(AppDatabase db, Deal deal)
    {
        if (deal == null)
            return "";
        var html = new StringBuilder(Style).Append("<div class=\"erp\" data-erp-tab>");
        List<ErpTargetSpec> targets;
        try
        {
            targets = ErpTargets.ForDealTab(db, deal);
        }
        catch (Exception ex)
        {
            return html.Append("<p class=\"bad\">").Append(E(Texts.Format(App.Translations.ErpTab.TargetsUnreadable, ex.Message))).Append("</p></div>").ToString();
        }

        if (targets.Count == 0)
        {
            html.Append("<p class=\"muted\">").Append(E(App.Translations.ErpTab.DealNoTarget)).Append("</p>");
            return html.Append("</div>").ToString();
        }

        var own = targets[0];
        foreach (var target in targets)
            AppendDealSection(db, deal, target, target == own, html);
        return html.Append("</div>").ToString();
    }

    private static void AppendDealSection(AppDatabase db, Deal deal, ErpTargetSpec target, bool isOwn, StringBuilder html)
    {
        var system = target.System;
        var rows = ErpLedger.OfDeal(db, system, deal);
        html.Append("<div class=\"section\" data-erp-target=\"").Append(E(target.Code)).Append("\"><h3>").Append(E(target.Label))
            .Append(isOwn ? "" : " <span class=\"muted\">(" + E(target.Can(ErpCapabilities.Applications) ? App.Translations.ErpTab.DeliveryApp : App.Translations.ErpTab.EarlierTarget) + ")</span>").Append("</h3>");
        if (!target.Enabled)
            html.Append("<p class=\"bad\">").Append(E(App.Translations.ErpTab.TargetDisabled)).Append("</p>");

        var canOrders = target.Can(ErpCapabilities.Orders);
        var canInvoices = target.Can(ErpCapabilities.InvoicesOut);

        var sale = rows.FirstOrDefault(r => r.Kind == ErpLedger.KindSale);
        if (canOrders)
        {
            if (sale == null)
                html.Append("<p class=\"muted\">").Append(Texts.Format(target.AutoExportOnWon ? App.Translations.ErpTab.NotYetAuto : App.Translations.ErpTab.NotYetStep, E(target.Code))).Append("</p>");
            else
            {
                html.Append("<h4>").Append(E(Texts.Format(App.Translations.ErpTab.BusinessCase, Label(sale.ErpNumber, App.Translations.ErpTab.NumberPending)))).Append("</h4>");
                var orders = rows.Where(r => r.Kind == ErpLedger.KindOrder).OrderBy(r => r.DateCreated).ToList();
                var invoices = rows.Where(r => r.Kind == ErpLedger.KindInvoice).ToDictionary(r => r.LocalId, r => r);
                if (orders.Count > 0)
                {
                    html.Append(Head(App.Translations.ErpTab.ColOrder, App.Translations.ErpTab.ColStatus, App.Translations.ErpTab.ColLines, App.Translations.ErpTab.ColInvoice, App.Translations.ErpTab.ColSynced));
                    foreach (var o in orders)
                        html.Append("<tr><td>").Append(E(Label(o.ErpNumber, App.Translations.ErpTab.NumberPending))).Append("</td><td>").Append(Status(o.State))
                            .Append("</td><td>").Append(E(o.Detail)).Append("</td><td>").Append(invoices.TryGetValue(o.LocalId, out var inv) ? E(inv.Detail) : "<span class=\"muted\">-</span>")
                            .Append("</td><td class=\"muted\">").Append(When(o.SyncedAt)).Append("</td></tr>");
                    html.Append("</table>");
                }
            }

            var offers = rows.Where(r => r.Kind == ErpLedger.KindOffer).OrderBy(r => r.DateCreated).ToList();
            if (offers.Count > 0)
            {
                html.Append("<h4>").Append(E(App.Translations.ErpTab.Offers)).Append("</h4><p class=\"muted\">").Append(E(Texts.Format(App.Translations.ErpTab.OffersHint, target.Code))).Append("</p>")
                    .Append(Head(App.Translations.ErpTab.ColOffer, App.Translations.ErpTab.ColStatus, App.Translations.ErpTab.ColLines, App.Translations.ErpTab.ColSynced));
                foreach (var o in offers)
                    html.Append("<tr><td>").Append(E(Label(o.ErpNumber, App.Translations.ErpTab.NumberPending))).Append("</td><td>").Append(Status(o.State))
                        .Append("</td><td>").Append(E(o.Detail)).Append("</td><td class=\"muted\">").Append(When(o.SyncedAt)).Append("</td></tr>");
                html.Append("</table>");
            }

            var subscriptions = rows.Where(r => r.Kind == ErpLedger.KindSubscription).ToList();
            if (subscriptions.Count > 0)
            {
                html.Append("<h4>").Append(E(App.Translations.ErpTab.Subscriptions)).Append("</h4>").Append(Head(App.Translations.ErpTab.ColService, App.Translations.ErpTab.ColState, Texts.Format(App.Translations.ErpTab.ColTermsIn, target.Code)));
                foreach (var s in subscriptions)
                    html.Append("<tr><td>").Append(E(s.Code)).Append("</td><td>").Append(Status(s.State)).Append("</td><td>").Append(E(s.Detail)).Append("</td></tr>");
                html.Append("</table>");
            }

            var exported = new HashSet<string>(rows.Where(r => r.Kind == ErpLedger.KindLine).Select(r => r.LocalId));
            var waiting = ErpMapper.ExportLines(db.DealItemSet.Where(i => i.Deal == deal).ToArray().Select(ErpMapper.Line))
                .Where(l => !exported.Contains(l.LocalId)).ToList();
            if (waiting.Count > 0 && isOwn)
                html.Append("<p><b>").Append(E(App.Translations.ErpTab.NotSentYet)).Append("</b> ").Append(E(string.Join(", ", waiting.Select(l => l.Name))))
                    .Append(" - ").Append(waiting.Any(l => l.AsOffer) ? (waiting.All(l => l.AsOffer) ? App.Translations.ErpTab.SendCreatesOffer : App.Translations.ErpTab.SendCreatesBoth) : App.Translations.ErpTab.SendCreatesOrder).Append("</p>");
        }

        var billingInvoices = rows.Where(r => r.Kind == ErpLedger.KindInvoice && (canInvoices || !rows.Any(o => o.Kind == ErpLedger.KindOrder && o.LocalId == r.LocalId))).OrderBy(r => r.DateCreated).ToList();
        var plans = rows.Where(r => r.Kind == ErpInvoicing.KindRecurring).OrderBy(r => r.DateCreated).ToList();
        if (canInvoices || billingInvoices.Count > 0 || plans.Count > 0)
        {
            html.Append("<h4>").Append(E(App.Translations.ErpTab.Billing)).Append("</h4>");
            if (billingInvoices.Count == 0 && plans.Count == 0)
                html.Append("<p class=\"muted\">").Append(App.Translations.ErpTab.NoInvoiceYet).Append("</p>");
            if (billingInvoices.Count > 0)
            {
                html.Append(Head("data-erp-billing", App.Translations.ErpTab.ColInvoice, App.Translations.ErpTab.ColState, App.Translations.ErpTab.ColDetail, App.Translations.ErpTab.ColSynced));
                foreach (var i in billingInvoices)
                    html.Append("<tr><td>").Append(E(Label(i.ErpNumber, App.Translations.ErpTab.NumberPending))).Append("</td><td>").Append(PaymentStatus(i.State))
                        .Append("</td><td>").Append(E(i.Detail)).Append("</td><td class=\"muted\">").Append(When(i.SyncedAt)).Append("</td></tr>");
                html.Append("</table>");
            }
            if (plans.Count > 0)
            {
                html.Append(Head("data-erp-plans", App.Translations.ErpTab.ColRecurringLine, App.Translations.ErpTab.ColState, App.Translations.ErpTab.ColPlan));
                foreach (var p in plans)
                    html.Append("<tr><td>").Append(E(p.Code)).Append("</td><td>").Append(Status(p.State)).Append("</td><td>").Append(E(p.Detail)).Append("</td></tr>");
                html.Append("</table>");
            }
        }

        var canApplications = target.Can(ErpCapabilities.Applications);
        if (canApplications)
        {
            var app = rows.FirstOrDefault(r => r.Kind == ErpApplications.KindApplication);
            var entitlements = rows.Where(r => r.Kind == ErpApplications.KindEntitlement).OrderBy(r => r.DateCreated).ToList();
            html.Append("<h4>").Append(E(App.Translations.ErpTab.Application)).Append("</h4>");
            if (app == null)
                html.Append("<p class=\"muted\">").Append(Texts.Format(App.Translations.ErpTab.NoApplication, E(target.Code))).Append("</p>");
            else
            {
                html.Append("<p data-erp-application>").Append(E(app.Detail)).Append(" <span class=\"muted\">(").Append(E(app.ErpId)).Append(", ").Append(When(app.SyncedAt)).Append(")</span></p>");
                if (entitlements.Count > 0)
                {
                    html.Append(Head("data-erp-entitlements", App.Translations.ErpTab.ColEntitlement, App.Translations.ErpTab.ColKind, App.Translations.ErpTab.ColDetail, App.Translations.ErpTab.ColSynced));
                    foreach (var e in entitlements)
                        html.Append("<tr><td>").Append(E(e.ErpId)).Append("</td><td>").Append(E(e.Code)).Append("</td><td>").Append(E(e.Detail))
                            .Append("</td><td class=\"muted\">").Append(When(e.SyncedAt)).Append("</td></tr>");
                    html.Append("</table>");
                }
                else
                    html.Append("<p class=\"muted\">").Append(E(App.Translations.ErpTab.NoEntitlement)).Append("</p>");
            }
        }

        if (!canOrders && !canInvoices && !canApplications)
            html.Append("<p class=\"muted\">").Append(E(Texts.Format(App.Translations.ErpTab.TargetHolds, ErpAdapters.DescribeCapabilities(target.Capabilities)))).Append("</p>");

        AppendErrors(html, rows);
        html.Append("</div>");
    }

    public static string ForCompany(AppDatabase db, Company company)
    {
        if (company == null)
            return "";
        var html = new StringBuilder(Style).Append("<div class=\"erp\" data-erp-tab>");
        List<ErpTargetSpec> targets;
        try
        {
            targets = ErpTargets.ForCompany(db, company);
        }
        catch (Exception ex)
        {
            return html.Append("<p class=\"bad\">").Append(E(Texts.Format(App.Translations.ErpTab.TargetsUnreadable, ex.Message))).Append("</p></div>").ToString();
        }
        if (targets.Count == 0)
        {
            html.Append("<p class=\"muted\">").Append(E(App.Translations.ErpTab.CompanyNotInErp)).Append("</p>");
            return html.Append("</div>").ToString();
        }
        foreach (var target in targets)
            AppendCompanySection(db, company, target, html);
        return html.Append("</div>").ToString();
    }

    private static void AppendCompanySection(AppDatabase db, Company company, ErpTargetSpec target, StringBuilder html)
    {
        var system = target.System;
        var rows = ErpLedger.OfCompany(db, system, company);
        html.Append("<div class=\"section\" data-erp-target=\"").Append(E(target.Code)).Append("\"><h3>").Append(E(target.Label)).Append("</h3>");
        var row = rows.FirstOrDefault(r => r.Kind == ErpLedger.KindCompany);
        if (row == null)
        {
            html.Append("<p class=\"muted\">").Append(E(Texts.Format(App.Translations.ErpTab.NotInYet, target.Code))).Append("</p></div>");
            return;
        }

        html.Append("<p>").Append(Texts.Format(App.Translations.ErpTab.InSince, E(target.Code), When(row.DateCreated), When(row.SyncedAt)));
        if (target.Can(ErpCapabilities.ChangesFeed))
            html.Append("; ").Append(Texts.Format(target.SyncFromErp ? App.Translations.ErpTab.ComeBackAuto : App.Translations.ErpTab.ComeBackWhenOn, E(target.Code)));
        else
            html.Append(".");
        html.Append("</p>");

        var contacts = rows.Where(r => r.Kind == ErpLedger.KindContact).ToList();
        if (contacts.Count > 0)
        {
            var ids = contacts.Select(c => Guid.TryParse(c.LocalId, out var g) ? g : Guid.Empty).ToList();
            var names = db.ContactSet.Where(c => c.Company == company).ToList().Where(c => ids.Contains(c.Id)).ToDictionary(c => c.Id.ToString(), ErpMapper.FullName);
            html.Append("<h4>").Append(E(App.Translations.ErpTab.Contacts)).Append("</h4>").Append(Head(App.Translations.ErpTab.ColContact, Texts.Format(App.Translations.ErpTab.ColRoleIn, target.Code)));
            foreach (var c in contacts)
                html.Append("<tr><td>").Append(E(names.TryGetValue(c.LocalId, out var n) ? n : c.LocalId)).Append("</td><td>")
                    .Append(E(string.IsNullOrEmpty(c.State) ? "-" : c.State)).Append("</td></tr>");
            html.Append("</table>");
        }

        var lists = rows.Where(r => r.Kind == ErpLedger.KindPriceList).ToList();
        foreach (var list in lists)
        {
            var prices = ErpPriceSnapshot.Read(list.Detail);
            var services = ServiceNames(ErpLedger.OfKind(db, system, ErpLedger.KindService));
            html.Append("<h4>").Append(E(Texts.Format(App.Translations.ErpTab.PriceList, list.ErpNumber))).Append("</h4><p class=\"muted\">").Append(E(App.Translations.ErpTab.PriceListHint)).Append("</p>")
                .Append(Head(App.Translations.ErpTab.ColService, App.Translations.ErpTab.ColPrice));
            foreach (var p in prices)
                html.Append("<tr><td>").Append(E(services.TryGetValue(p.Key, out var name) ? name : p.Key)).Append("</td><td>")
                    .Append(p.Value.ToString("#,##0.##")).Append(" ").Append(E(list.Code)).Append("</td></tr>");
            html.Append("</table>");
        }

        var sales = rows.Where(r => r.Kind == ErpLedger.KindSale).ToList();
        if (sales.Count > 0)
        {
            html.Append("<h4>").Append(E(App.Translations.ErpTab.BusinessCases)).Append("</h4>").Append(Head(App.Translations.ErpTab.ColNumber, App.Translations.ErpTab.ColDeal));
            foreach (var s in sales)
                html.Append("<tr><td>").Append(E(Label(s.ErpNumber, App.Translations.ErpTab.Pending))).Append("</td><td>")
                    .Append(s.Deal != null ? E($"{s.Deal.DealNumber} {s.Deal.Name}") : "<span class=\"muted\">" + E(Texts.Format(App.Translations.ErpTab.StartedIn, target.Code, s.Detail)) + "</span>").Append("</td></tr>");
            html.Append("</table>");
        }

        var invoices = rows.Where(r => r.Kind == ErpLedger.KindInvoice && target.Can(ErpCapabilities.InvoicesOut)).OrderBy(r => r.DateCreated).ToList();
        if (invoices.Count > 0)
        {
            html.Append("<h4>").Append(E(App.Translations.ErpTab.Billing)).Append("</h4>").Append(Head(App.Translations.ErpTab.ColInvoice, App.Translations.ErpTab.ColState, App.Translations.ErpTab.ColDeal, App.Translations.ErpTab.ColDetail));
            foreach (var i in invoices)
                html.Append("<tr><td>").Append(E(Label(i.ErpNumber, App.Translations.ErpTab.Pending))).Append("</td><td>").Append(PaymentStatus(i.State)).Append("</td><td>")
                    .Append(E(i.Deal?.DealNumber ?? "")).Append("</td><td>").Append(E(i.Detail)).Append("</td></tr>");
            html.Append("</table>");
        }

        AppendErrors(html, rows);
        html.Append("</div>");
    }

    internal static Dictionary<string, string> ServiceNames(IEnumerable<ErpLink> rows) =>
        rows.Where(r => !string.IsNullOrEmpty(r.ErpId))
            .GroupBy(r => r.ErpId)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.DateCreated)
                .Select(r => string.IsNullOrEmpty(r.Detail) ? r.Code : r.Detail)
                .FirstOrDefault(n => !string.IsNullOrEmpty(n)) ?? g.Key);

    private static void AppendErrors(StringBuilder html, IEnumerable<ErpLink> rows)
    {
        var failed = rows.Where(r => !string.IsNullOrEmpty(r.LastError)).ToList();
        if (failed.Count == 0)
            return;
        html.Append("<h4 class=\"bad\">").Append(E(App.Translations.ErpTab.LastErrors)).Append("</h4><ul>");
        foreach (var r in failed)
            html.Append("<li>").Append(E(r.Kind)).Append(": ").Append(E(r.LastError)).Append("</li>");
        html.Append("</ul>");
    }

    private static string Status(string state)
    {
        if (string.IsNullOrEmpty(state))
            return "<span class=\"muted\">-</span>";
        var css = state == ErpOrderStatus.Cancelled || state == ErpOrderStatus.Declined || state == ErpPull.SubscriptionEnded || state == ErpOfferStatus.Expired || state == ErpInvoicing.PlanEnded ? "bad" : "ok";
        return $"<span class=\"{css}\">{E(state)}</span>";
    }

    private static string PaymentStatus(string state)
    {
        if (string.IsNullOrEmpty(state))
            return "<span class=\"muted\">-</span>";
        var css = string.Equals(state, ErpInvoicing.PaidState, StringComparison.OrdinalIgnoreCase) ? "ok" : state.EndsWith("CANCELLED", StringComparison.OrdinalIgnoreCase) ? "bad" : "";
        return css.Length == 0 ? E(state) : $"<span class=\"{css}\">{E(state)}</span>";
    }

    private static string Label(string value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;
    private static string When(DateTime? at) => at.HasValue ? at.Value.ToString("d.M.yyyy HH:mm") : "-";
    private static string E(string text) => WebUtility.HtmlEncode(text ?? "");

    private static string Head(params string[] columns)
    {
        var attr = columns.Length > 0 && columns[0].StartsWith("data-", StringComparison.Ordinal) ? " " + columns[0] : "";
        var cells = attr.Length > 0 ? columns.Skip(1) : columns;
        return "<table" + attr + "><tr>" + string.Concat(cells.Select(c => "<th>" + E(c) + "</th>")) + "</tr>";
    }
}
