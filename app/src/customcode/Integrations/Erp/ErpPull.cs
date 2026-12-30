namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

public static class ErpPull
{
    public const string CursorKey = "changes";

    public sealed class Report
    {
        public List<string> Changes = new List<string>();
        public DateTime? Until;
        public override string ToString() => Changes.Count == 0 ? App.Translations.Integrations.PullNoChange : string.Join("; ", Changes);
    }

    public static Report Run(AppDatabase db, IChangesFeed erp, DateTime today)
    {
        var system = erp.SystemName;
        var request = BuildRequest(db, system);
        var report = new Report();
        if (request.CompanyIds.Count == 0 && request.PriceListIds.Count == 0 && request.SaleIds.Count == 0)
            return report;

        var set = erp.ReadChanges(request);
        Apply(db, system, set, today, report);

        ErpLedger.Record(db, system, ErpLedger.KindCursor, CursorKey, "", number: set.Until.ToString("o", CultureInfo.InvariantCulture));
        report.Until = set.Until;
        return report;
    }

    public static Report RunScoped(AppDatabase db, IChangesFeed erp, DateTime today, string kind, string erpId)
    {
        if (kind == "all")
            return Run(db, erp, today);
        var set = erp.ReadChanges(ScopedRequest(db, erp.SystemName, kind, erpId));
        return ApplyScoped(db, erp.SystemName, set, today, kind, erpId);
    }

    public static Report ApplyPushed(AppDatabase db, string system, ErpChangeSet set, DateTime today, string kind, string erpId)
    {
        ScopedRequest(db, system, kind, erpId);
        var scoped = new ErpChangeSet { Until = set.Until };
        switch (kind)
        {
            case "company":
                scoped.Companies.AddRange(set.Companies.Where(c => SameId(c.Id, erpId)));
                scoped.PriceLists.AddRange(set.PriceLists);
                scoped.Sales.AddRange(set.Sales.Where(s => SameId(s.CompanyId, erpId)));
                break;
            case "pricelist":
                scoped.PriceLists.AddRange(set.PriceLists);
                break;
            case "sale":
                scoped.Sales.AddRange(set.Sales.Where(s => SameId(s.Id, erpId)));
                break;
        }
        return ApplyScoped(db, system, scoped, today, kind, erpId);
    }

    private static Report ApplyScoped(AppDatabase db, string system, ErpChangeSet set, DateTime today, string kind, string erpId)
    {
        var report = new Report();
        Apply(db, system, set, today, report);
        if (kind == "sale" && set.Sales.Count > 0 && ErpLedger.FindByErpId(db, system, ErpLedger.KindSale, erpId) == null)
            throw new BusinessException(App.Translations.Integrations.BusinessCaseBelongsCompanyCloseveo);
        return report;
    }

    private static ErpChangeRequest ScopedRequest(AppDatabase db, string system, string kind, string erpId)
    {
        var request = new ErpChangeRequest();
        switch (kind)
        {
            case "company":
                {
                    var row = ErpLedger.FindByErpId(db, system, ErpLedger.KindCompany, erpId)
                        ?? throw new BusinessException(Texts.Format(App.Translations.Integrations.CompanyLinkedCloseveoCompanyCompany, system));
                    request.CompanyIds.Add(erpId);
                    if (row.Company != null)
                    {
                        request.PriceListIds.AddRange(ErpLedger.OfCompany(db, system, row.Company, ErpLedger.KindPriceList).Select(r => r.ErpId).Where(Valid));
                        request.SaleIds.AddRange(ErpLedger.OfCompany(db, system, row.Company, ErpLedger.KindSale).Select(r => r.ErpId).Where(Valid));
                    }
                    break;
                }
            case "pricelist":
                if (ErpLedger.FindByErpId(db, system, ErpLedger.KindPriceList, erpId) == null)
                    throw new BusinessException(App.Translations.Integrations.PriceListOneCloseveoKeeps);
                request.PriceListIds.Add(erpId);
                break;
            case "sale":
                request.SaleIds.Add(erpId);
                break;
            default:
                throw new BusinessException(Texts.Format(App.Translations.Integrations.UnknownKindCompanyPricelistSale, kind));
        }
        return request;
    }

    private static bool SameId(string a, string b) => Guid.TryParse(a, out var x) && Guid.TryParse(b, out var y) && x == y;

    public static ErpChangeRequest BuildRequest(AppDatabase db, string system)
    {
        var cursor = ErpLedger.Find(db, system, ErpLedger.KindCursor, CursorKey);
        var request = new ErpChangeRequest
        {
            Since = DateTime.TryParse(cursor?.ErpNumber, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var since) ? since : (DateTime?)null,
            CompanyIds = ErpLedger.OfKind(db, system, ErpLedger.KindCompany).Select(r => r.ErpId).Where(Valid).Distinct().ToList(),
            PriceListIds = ErpLedger.OfKind(db, system, ErpLedger.KindPriceList).Select(r => r.ErpId).Where(Valid).Distinct().ToList(),
        };

        var openDeals = new HashSet<Guid>(
            ErpLedger.OfKind(db, system, ErpLedger.KindOrder).Where(o => !ErpOrderStatus.IsFinal(o.State) && o.Deal != null).Select(o => o.Deal.Id)
            .Concat(ErpLedger.OfKind(db, system, ErpLedger.KindOffer).Where(o => !ErpOfferStatus.IsFinal(o.State) && o.Deal != null).Select(o => o.Deal.Id))
            .Concat(ErpLedger.OfKind(db, system, ErpLedger.KindSubscription).Where(s => s.State != SubscriptionEnded && s.Deal != null).Select(s => s.Deal.Id)));
        request.SaleIds = ErpLedger.OfKind(db, system, ErpLedger.KindSale)
            .Where(s => Valid(s.ErpId) && (s.Deal == null || openDeals.Contains(s.Deal.Id)))
            .Select(s => s.ErpId).Distinct().ToList();
        return request;
    }

    public const string SubscriptionActive = "ACTIVE";
    public const string SubscriptionEnded = "ENDED";

    public static void Apply(AppDatabase db, string system, ErpChangeSet set, DateTime today, Report report)
    {
        foreach (var company in set.Companies)
            ApplyCompany(db, system, company, report);
        foreach (var list in set.PriceLists)
            ApplyPriceList(db, system, list, report);
        foreach (var sale in set.Sales)
            ApplySale(db, system, sale, today, report);
        ApplyInvoices(db, system, set.Invoices, report);
    }

    public static void ApplyInvoices(AppDatabase db, string system, IEnumerable<ErpInvoiceState> invoices, Report report)
    {
        foreach (var invoice in invoices ?? Enumerable.Empty<ErpInvoiceState>())
        {
            var row = ErpLedger.FindByErpId(db, system, ErpLedger.KindInvoice, invoice.Id);
            if (row == null)
            {
                var key = ErpExternalId.LocalIdOf(ErpLedger.KindInvoice, invoice.ExternalId);
                row = key == null ? null : ErpLedger.Find(db, system, ErpLedger.KindInvoice, key);
            }
            if (row == null)
            {
                report.Changes.Add(Texts.Format(App.Translations.Integrations.PullInvoiceIgnored, string.IsNullOrEmpty(invoice.Number) ? invoice.Id : invoice.Number) + (string.IsNullOrEmpty(invoice.ExternalId) ? "" : $" ({invoice.ExternalId})"));
                continue;
            }
            var state = string.IsNullOrEmpty(invoice.Status) ? row.State : invoice.Status;
            var number = string.IsNullOrEmpty(invoice.Number) ? row.ErpNumber : invoice.Number;
            var detail = invoice.Describe();
            if (row.State == state && row.ErpNumber == number && row.Detail == detail)
                continue;
            var previous = row.State;
            ErpLedger.Record(db, system, ErpLedger.KindInvoice, row.LocalId, string.IsNullOrEmpty(invoice.Id) ? row.ErpId : invoice.Id, number: number, state: state, detail: detail);
            report.Changes.Add(Texts.Format(App.Translations.Integrations.PullInvoiceState, number, previous == state ? state : previous + " -> " + state) + (row.Deal != null ? " " + Texts.Format(App.Translations.Integrations.PullOnDeal, row.Deal.DealNumber) : ""));
            if (previous != state && string.Equals(state, ErpInvoicing.PaidState, StringComparison.OrdinalIgnoreCase) && row.Deal != null)
                ErpNotes.Add(db, row.Deal, Texts.Format(App.Translations.Integrations.PullInvoicePaidTitle, system, number), Texts.Format(App.Translations.Integrations.PullInvoicePaidText, number, detail), needsAttention: false);
        }
    }

    private static void ApplyCompany(AppDatabase db, string system, ErpCompanyState state, Report report)
    {
        var row = ErpLedger.FindByErpId(db, system, ErpLedger.KindCompany, state.Id);
        var company = row?.Company;
        if (company == null)
            return;

        var fingerprint = state.Data.Fingerprint();
        if (row.Fingerprint != fingerprint)
        {
            var changed = new List<string>();
            Set(company.Name, state.Data.Name, v => company.Name = v, App.Translations.Integrations.PullFieldName, changed);
            Set(company.ICO, state.Data.Ico, v => company.ICO = v, "IČO", changed);
            if (company.Placeholder && (!string.IsNullOrWhiteSpace(state.Data.Name) || InquiryIdentityUtils.Digits(state.Data.Ico).Length > 0))
                company.Placeholder = false;
            Set(company.VAT, state.Data.Vat, v => company.VAT = v, "DIČ", changed);
            Set(company.City, state.Data.City, v => company.City = v, App.Translations.Integrations.PullFieldCity, changed);
            Set(company.ZIP, state.Data.Zip, v => company.ZIP = v, App.Translations.Integrations.PullFieldZip, changed);
            if (state.Data.Country != null && ErpMapper.NormalizeCountry(company.Country) != state.Data.Country)
            {
                company.Country = state.Data.Country;
                changed.Add(App.Translations.Integrations.PullFieldCountry);
            }
            var dueDays = state.Data.PaymentDueDays ?? 0;
            if (company.PaymentDueDays != dueDays)
            {
                company.PaymentDueDays = dueDays;
                changed.Add(App.Translations.Integrations.PullFieldPaymentTerms);
            }
            if (!Same(ErpMapper.StreetLine(company), state.Data.Street))
            {

                company.Street = state.Data.Street ?? "";
                company.HomeNumber = "";
                changed.Add(App.Translations.Integrations.PullFieldStreet);
            }
            db.SaveChangesWithoutEventPropagation();
            ErpLedger.Record(db, system, ErpLedger.KindCompany, row.LocalId, row.ErpId, fingerprint: fingerprint);
            if (changed.Count > 0)
                report.Changes.Add(Texts.Format(App.Translations.Integrations.PullCompanyChanged, company.Name, string.Join(", ", changed)));
        }

        foreach (var contact in state.Contacts)
            ApplyContact(db, system, company, contact, report);
    }

    private static void ApplyContact(AppDatabase db, string system, Company company, ErpContactState state, Report report)
    {
        var row = ErpLedger.FindByErpId(db, system, ErpLedger.KindContact, state.Id);
        var fingerprint = state.Data.Fingerprint();
        var roles = ErpSync.RolesText(state.Data);

        if (row == null)
        {
            Contact local;
            var ours = ErpExternalId.LocalIdOf(ErpLedger.KindContact, state.ExternalId);
            if (ours != null)
            {

                local = Guid.TryParse(ours, out var ourId) ? db.ContactSet.FirstOrDefault(c => c.Id == ourId) : null;
                if (local == null || ErpLedger.Find(db, system, ErpLedger.KindContact, ours) != null)
                    return;
            }
            else
            {

                var email = (state.Data.Email ?? "").Trim();
                local = email.Length == 0 ? null
                    : db.ContactSet.Where(c => c.Company == company).ToList().FirstOrDefault(c => string.Equals((c.Email ?? "").Trim(), email, StringComparison.OrdinalIgnoreCase));
                if (local != null && ErpLedger.Find(db, system, ErpLedger.KindContact, local.Id.ToString()) != null)
                    return;
            }
            var created = local == null;
            if (local == null)
            {
                var (name, surname) = ErpMapper.SplitName(state.Data.Name);
                local = db.ContactSet.Add(new Contact { Name = name, Surname = surname, Company = company });
            }
            WriteContact(db, local, state.Data);
            db.SaveChangesWithoutEventPropagation();
            ErpLedger.Record(db, system, ErpLedger.KindContact, local.Id.ToString(), state.Id, company: company, fingerprint: fingerprint,
                state: state.Active ? roles : "DISABLED");
            report.Changes.Add(created ? Texts.Format(App.Translations.Integrations.PullNewContact, state.Data.Name, company.Name) : Texts.Format(App.Translations.Integrations.PullContactLinked, state.Data.Name));
            return;
        }

        var wasDisabled = row.State == "DISABLED";
        if (row.Fingerprint == fingerprint && wasDisabled == !state.Active)
            return;

        var changed = false;
        if (Guid.TryParse(row.LocalId, out var contactId))
        {
            var local = db.ContactSet.FirstOrDefault(c => c.Id == contactId);
            if (local != null && WriteContact(db, local, state.Data))
            {
                db.SaveChangesWithoutEventPropagation();
                changed = true;
            }
        }
        ErpLedger.Record(db, system, ErpLedger.KindContact, row.LocalId, row.ErpId, fingerprint: fingerprint, state: state.Active ? roles : "DISABLED");
        if (changed || wasDisabled == state.Active)
            report.Changes.Add(Texts.Format(state.Active ? App.Translations.Integrations.PullContactChanged : App.Translations.Integrations.PullContactDisabled, state.Data.Name));
    }

    private static bool WriteContact(AppDatabase db, Contact local, ErpContactData data)
    {
        var before = ErpMapper.Contact(local, ContactRoles.Of(local)).Fingerprint();
        var (name, surname) = ErpMapper.SplitName(data.Name);
        if (!Same(ErpMapper.FullName(local), data.Name))
        {
            local.Name = name;
            local.Surname = surname;
        }
        local.Role = data.Title ?? "";
        local.Email = data.Email ?? "";
        local.Phone = data.Phone ?? "";
        ContactRoles.Set(db, local, ContactRoles.MergeFromErp(ContactRoles.Of(local), data.Roles));
        return ErpMapper.Contact(local, ContactRoles.Of(local)).Fingerprint() != before;
    }

    private static void ApplyPriceList(AppDatabase db, string system, ErpPriceListState state, Report report)
    {
        var row = ErpLedger.FindByErpId(db, system, ErpLedger.KindPriceList, state.Id);
        if (row == null)
            return;

        if (ErpMapper.IsCustomerPriceList(row.LocalId))
            CustomerPrices.Mirror(db, system, row, state, report);

        var snapshot = state.Snapshot();
        if (row.Detail == snapshot)
            return;

        var known = ErpPriceSnapshot.Read(row.Detail);
        var isGlobal = ErpMapper.IsCataloguePriceList(row.LocalId);
        var changed = 0;

        foreach (var price in state.Rows)
        {
            if (known.TryGetValue(price.ServiceId, out var seen) && seen == price.Price)
                continue;
            changed++;
            if (!isGlobal)
                continue;

            var service = ErpLedger.FindByErpId(db, system, ErpLedger.KindService, price.ServiceId);
            if (service == null || !service.LocalId.StartsWith("PI:", StringComparison.Ordinal) || !Guid.TryParse(service.LocalId.Substring(3), out var priceItemId))
                continue;
            var item = db.PriceItemSet.FirstOrDefault(i => i.Id == priceItemId);
            if (item == null)
                continue;
            if (item.PriceItemType?.Code == PriceItemTypeCodes.Band && item.From > 0m)
                item.From = price.Price;
            else
                item.Price = price.Price;
            report.Changes.Add(Texts.Format(App.Translations.Integrations.PullPriceFrom, item.Name, item.PriceTier?.Product?.Name, price.Price.ToString("0.##", CultureInfo.InvariantCulture), state.Name));
        }

        db.SaveChangesWithoutEventPropagation();
        ErpLedger.Record(db, system, ErpLedger.KindPriceList, row.LocalId, row.ErpId, detail: snapshot, number: state.Name);
        if (!isGlobal && changed > 0)
            report.Changes.Add(Texts.Format(App.Translations.Integrations.PullPriceListChanged, state.Name, changed));
    }

    private static void ApplySale(AppDatabase db, string system, ErpSaleState state, DateTime today, Report report)
    {
        var saleRow = ErpLedger.FindByErpId(db, system, ErpLedger.KindSale, state.Id) ?? Relink(db, system, state, report);
        if (saleRow == null)
        {

            var companyRow = ErpLedger.FindByErpId(db, system, ErpLedger.KindCompany, state.CompanyId);
            if (companyRow?.Company == null)
                return;
            saleRow = ErpLedger.Record(db, system, ErpLedger.KindSale, "erp:" + state.Id, state.Id, company: companyRow.Company,
                number: state.Number, detail: state.Name);
            report.Changes.Add(Texts.Format(App.Translations.Integrations.PullSaleStarted, state.Number, state.Name, companyRow.Company.Name));
        }
        else if (!string.IsNullOrEmpty(state.Number) && saleRow.ErpNumber != state.Number)
        {
            ErpLedger.Record(db, system, ErpLedger.KindSale, saleRow.LocalId, saleRow.ErpId, number: state.Number);
        }

        var deal = saleRow.Deal;
        var company = saleRow.Company ?? deal?.Company;

        foreach (var order in state.Orders)
        {
            var row = ErpLedger.FindByErpId(db, system, ErpLedger.KindOrder, order.Id) ?? Relink(db, system, deal, company, order, report)
                ?? FromOffer(db, system, deal, company, order, report);
            if (row == null)
            {
                ErpLedger.Record(db, system, ErpLedger.KindOrder, "erp:" + order.Id, order.Id, deal, company, number: order.Number, state: order.Status,
                    detail: string.Join(", ", order.Lines.Select(l => l.Name)));
                var what = Texts.Format(App.Translations.Integrations.PullOrderCreated, order.Number, string.Join(", ", order.Lines.Select(l => l.Name)));
                report.Changes.Add(what + (deal != null ? " " + Texts.Format(App.Translations.Integrations.PullOnDeal, deal.DealNumber) : ""));
                if (deal != null)
                    ErpNotes.Add(db, deal, Texts.Format(App.Translations.Integrations.PullNewOrderTitle, system, order.Number), Texts.Format(App.Translations.Integrations.PullNewOrderText, system, string.Join(", ", order.Lines.Select(l => $"{l.Name} {l.Quantity:0.##} × {l.UnitPrice:0.##}"))), needsAttention: false);
            }
            else if (row.State != order.Status || (!string.IsNullOrEmpty(order.Number) && row.ErpNumber != order.Number))
            {
                var previous = row.State;
                var numbered = string.IsNullOrEmpty(row.ErpNumber) && !string.IsNullOrEmpty(order.Number);
                ErpLedger.Record(db, system, ErpLedger.KindOrder, row.LocalId, row.ErpId, number: order.Number, state: order.Status);
                if (numbered)
                    report.Changes.Add(Texts.Format(App.Translations.Integrations.PullOrderNumbered, order.Number, row.Detail));
                if (previous != order.Status)
                {
                    report.Changes.Add(Texts.Format(App.Translations.Integrations.PullOrderState, order.Number, previous, order.Status));

                    if (ErpOrderStatus.IsFinal(order.Status) && !ErpOrderStatus.IsFinal(previous) && deal != null)
                        ErpNotes.Add(db, deal, Texts.Format(App.Translations.Integrations.PullOrderFinalTitle, system, order.Number, order.Status.ToLowerInvariant()),
                            Texts.Format(App.Translations.Integrations.PullOrderFinalText, order.Number, row.Detail, order.Status.ToLowerInvariant(), system),
                            needsAttention: true);
                }
            }

            foreach (var line in order.Lines)
            {
                var lineRow = ErpLedger.FindByErpId(db, system, ErpLedger.KindLine, line.Id);
                if (lineRow == null && deal != null)
                {

                    lineRow = ErpLedger.OfDeal(db, system, deal, ErpLedger.KindLine)
                        .FirstOrDefault(l => string.IsNullOrEmpty(l.ErpId) && l.ErpNumber == row?.LocalId && ServiceMatches(db, system, l.Code, line.ServiceId));
                    if (lineRow != null)
                        ErpLedger.Record(db, system, ErpLedger.KindLine, lineRow.LocalId, line.Id);
                }
            }
        }

        foreach (var order in state.Orders.Where(o => o.Invoice != null))
            ApplyInvoice(db, system, deal, company, order, report);

        foreach (var offer in state.Offers)
            ApplyOffer(db, system, deal, company, offer, report);

        foreach (var subscription in state.Subscriptions)
            ApplySubscription(db, system, deal, company, subscription, today, report);

        if (deal != null)
            ErpSync.WriteDealIds(db, system, deal, saleRow, db.DealItemSet.Where(i => i.Deal == deal).ToArray());
    }

    private static ErpLink FromOffer(AppDatabase db, string system, Deal deal, Company company, ErpOrderState order, Report report)
    {
        var key = ErpExternalId.LocalIdOf(ErpLedger.KindOffer, order.ExternalId);
        if (key == null || deal == null || !key.EndsWith(":order", StringComparison.Ordinal) || !key.StartsWith(deal.Id + ":", StringComparison.Ordinal))
            return null;
        if (ErpLedger.Find(db, system, ErpLedger.KindOrder, key) != null)
            return null;

        var offerKey = key.Substring(0, key.Length - ":order".Length);
        var offer = ErpLedger.Find(db, system, ErpLedger.KindOffer, offerKey);
        var row = ErpLedger.Record(db, system, ErpLedger.KindOrder, key, order.Id, deal, company, number: order.Number, state: order.Status,
            detail: string.Join(", ", order.Lines.Select(l => l.Name)));
        foreach (var line in order.Lines)
        {
            var itemId = ErpExternalId.LocalIdOf(ErpLedger.KindLine, line.ExternalId);
            if (itemId == null)
                continue;
            var service = string.IsNullOrEmpty(line.ServiceId) ? null : ErpLedger.FindByErpId(db, system, ErpLedger.KindService, line.ServiceId);
            ErpLedger.Record(db, system, ErpLedger.KindLine, itemId, line.Id, deal, company, code: service?.LocalId, number: key);
        }
        var offerLabel = offer != null && !string.IsNullOrEmpty(offer.ErpNumber) ? offer.ErpNumber : offerKey;
        report.Changes.Add(Texts.Format(App.Translations.Integrations.PullOfferConfirmed, offerLabel, order.Number, deal.DealNumber));
        ErpNotes.Add(db, deal, Texts.Format(App.Translations.Integrations.PullOfferConfirmedTitle, system, offerLabel),
            Texts.Format(App.Translations.Integrations.PullOfferConfirmedText, offerLabel, system, order.Number, row.Detail), needsAttention: false);
        return row;
    }

    private static void ApplyInvoice(AppDatabase db, string system, Deal deal, Company company, ErpOrderState order, Report report)
    {
        var orderRow = ErpLedger.FindByErpId(db, system, ErpLedger.KindOrder, order.Id);
        if (orderRow == null)
            return;
        var invoice = order.Invoice;
        var row = ErpLedger.Find(db, system, ErpLedger.KindInvoice, orderRow.LocalId);
        var detail = invoice.Describe();
        if (row != null && row.State == invoice.Status && row.ErpNumber == (invoice.Number ?? "") && row.Detail == detail)
            return;
        ErpLedger.Record(db, system, ErpLedger.KindInvoice, orderRow.LocalId, invoice.Id, deal, company, number: invoice.Number ?? "", state: invoice.Status, detail: detail);
        report.Changes.Add(Texts.Format(App.Translations.Integrations.PullOrderInvoice, order.Number, detail));
    }

    private static void ApplyOffer(AppDatabase db, string system, Deal deal, Company company, ErpOfferState offer, Report report)
    {
        var row = ErpLedger.FindByErpId(db, system, ErpLedger.KindOffer, offer.Id);
        if (row == null)
        {
            var key = ErpExternalId.LocalIdOf(ErpLedger.KindOffer, offer.ExternalId);
            if (key == null || deal == null || !key.StartsWith(deal.Id + ":", StringComparison.Ordinal))
                return;
            row = ErpLedger.Record(db, system, ErpLedger.KindOffer, key, offer.Id, deal, company, number: offer.Number, state: offer.Status);
            report.Changes.Add(Texts.Format(App.Translations.Integrations.PullOfferRelinked, offer.Number, deal.DealNumber));
        }
        if (row.State == offer.Status && row.ErpNumber == (offer.Number ?? row.ErpNumber))
            return;

        var previous = row.State;
        ErpLedger.Record(db, system, ErpLedger.KindOffer, row.LocalId, row.ErpId, number: offer.Number ?? row.ErpNumber, state: offer.Status);
        if (previous == offer.Status)
            return;
        var label = string.IsNullOrEmpty(offer.Number) ? row.ErpId : offer.Number;
        report.Changes.Add(Texts.Format(App.Translations.Integrations.PullOfferState, label, previous, offer.Status));
        if (deal == null)
            return;
        if (offer.Status == ErpOfferStatus.Declined || offer.Status == ErpOfferStatus.Expired || offer.Status == ErpOfferStatus.Cancelled)
            ErpNotes.Add(db, deal, Texts.Format(App.Translations.Integrations.PullOfferFinalTitle, system, label, offer.Status.ToLowerInvariant()),
                Texts.Format(App.Translations.Integrations.PullOfferFinalText, label, row.Detail, offer.Status.ToLowerInvariant(), system)
                + " " + (offer.Status == ErpOfferStatus.Expired ? App.Translations.Integrations.PullOfferRenew : App.Translations.Integrations.PullDecideForDeal),
                needsAttention: true);
        else if (offer.Status == ErpOfferStatus.Sent)
            ErpNotes.Add(db, deal, Texts.Format(App.Translations.Integrations.PullOfferSentTitle, system, label), offer.ValidUntil.HasValue
                    ? Texts.Format(App.Translations.Integrations.PullOfferSentUntil, label, row.Detail, system, $"{offer.ValidUntil:d.M.yyyy}")
                    : Texts.Format(App.Translations.Integrations.PullOfferSent, label, row.Detail, system), needsAttention: false);
    }

    private static ErpLink Relink(AppDatabase db, string system, ErpSaleState state, Report report)
    {
        var dealKey = ErpExternalId.LocalIdOf(ErpLedger.KindSale, state.ExternalId);
        var deal = Guid.TryParse(dealKey, out var dealId) ? db.DealSet.FirstOrDefault(d => d.Id == dealId) : null;
        if (deal == null)
            return null;
        report.Changes.Add(Texts.Format(App.Translations.Integrations.PullSaleRelinked, state.Number, deal.DealNumber));
        return ErpLedger.Record(db, system, ErpLedger.KindSale, dealKey, state.Id, deal, deal.Company, number: state.Number, detail: state.Name);
    }

    private static ErpLink Relink(AppDatabase db, string system, Deal deal, Company company, ErpOrderState order, Report report)
    {
        var orderKey = ErpExternalId.LocalIdOf(ErpLedger.KindOrder, order.ExternalId);
        if (orderKey == null || deal == null || !orderKey.StartsWith(deal.Id + ":", StringComparison.Ordinal) || ErpLedger.Find(db, system, ErpLedger.KindOrder, orderKey) != null)
            return null;

        var row = ErpLedger.Record(db, system, ErpLedger.KindOrder, orderKey, order.Id, deal, company, number: order.Number, state: order.Status,
            detail: string.Join(", ", order.Lines.Select(l => l.Name)));
        foreach (var line in order.Lines)
        {
            var itemId = ErpExternalId.LocalIdOf(ErpLedger.KindLine, line.ExternalId);
            if (itemId == null)
                continue;
            var service = string.IsNullOrEmpty(line.ServiceId) ? null : ErpLedger.FindByErpId(db, system, ErpLedger.KindService, line.ServiceId);
            ErpLedger.Record(db, system, ErpLedger.KindLine, itemId, line.Id, deal, company, code: service?.LocalId, number: orderKey);
        }
        report.Changes.Add(Texts.Format(App.Translations.Integrations.PullOrderRelinked, order.Number, deal.DealNumber, row.Detail));
        return row;
    }

    private static bool ServiceMatches(AppDatabase db, string system, string serviceKey, string serviceId)
    {
        var service = string.IsNullOrEmpty(serviceKey) ? null : ErpLedger.Find(db, system, ErpLedger.KindService, serviceKey);
        return service != null && service.ErpId == serviceId;
    }

    private static void ApplySubscription(AppDatabase db, string system, Deal deal, Company company, ErpSubscriptionState state, DateTime today, Report report)
    {

        var lineRow = state.OrderLineIds.Select(id => ErpLedger.FindByErpId(db, system, ErpLedger.KindLine, id)).FirstOrDefault(r => r != null);
        var localId = lineRow?.LocalId ?? "erp:" + state.Id;
        var row = ErpLedger.Find(db, system, ErpLedger.KindSubscription, localId) ?? ErpLedger.FindByErpId(db, system, ErpLedger.KindSubscription, state.Id);
        var fingerprint = state.Fingerprint();
        var status = state.Active(today) ? SubscriptionActive : SubscriptionEnded;

        if (row != null && row.Fingerprint == fingerprint && row.State == status)
            return;

        var first = row == null;
        ErpLedger.Record(db, system, ErpLedger.KindSubscription, row?.LocalId ?? localId, state.Id, deal, company,
            code: state.Name, fingerprint: fingerprint, state: status, detail: state.Describe());

        var lineChanged = false;
        if (lineRow != null && Guid.TryParse(lineRow.LocalId, out var dealItemId))
        {
            var item = db.DealItemSet.FirstOrDefault(i => i.Id == dealItemId);
            if (item != null)
                lineChanged = WriteTerms(db, item, state);
        }

        var where = deal != null ? " " + Texts.Format(App.Translations.Integrations.PullOnDeal, deal.DealNumber) : company != null ? " " + Texts.Format(App.Translations.Integrations.PullForCompany, company.Name) : "";
        if (!first)
            report.Changes.Add(Texts.Format(App.Translations.Integrations.PullSubscriptionChanged, state.Name, where, state.Describe()));
        else if (lineRow == null)
            report.Changes.Add(Texts.Format(App.Translations.Integrations.PullSubscriptionInErp, state.Name, where));
        else if (lineChanged)
            report.Changes.Add(Texts.Format(App.Translations.Integrations.PullBillingTerms, state.Name, where, state.Describe()));
    }

    private static bool WriteTerms(AppDatabase db, DealItem item, ErpSubscriptionState state)
    {
        var before = TermsFingerprint(item);

        var quantity = decimal.Truncate(state.Quantity) == state.Quantity ? (long)state.Quantity : item.Count;

        if (item.Count > 0 || quantity != 1)
            item.Count = quantity;

        var months = state.BillingMonths <= 0 ? 1 : state.BillingMonths;
        var monthly = Math.Round(state.UnitPrice / months, 2);
        if (item.PriceItemType?.Code == PriceItemTypeCodes.Band && item.From > 0m)
            item.From = monthly;
        else
            item.Price = monthly;
        item.BillingMonths = months == 1 && item.BillingMonths == 0 ? 0 : months;
        item.ValidFrom = state.ValidFrom;
        item.NextBilling = state.NextBilling;
        item.EndOfMonthBilling = state.LastDayOfMonth;

        var after = TermsFingerprint(item);
        if (before == after)
            return false;

        db.SaveChangesWithoutEventPropagation();
        if (item.Deal != null)
        {
            DealUtils.DealValueUtils.Recalculate(db, item.Deal);
            db.SaveChangesWithoutEventPropagation();
        }
        return true;
    }

    private static string TermsFingerprint(DealItem item) => ErpFingerprint.Of(item.Count.ToString(), item.Price.ToString(CultureInfo.InvariantCulture),
        item.From.ToString(CultureInfo.InvariantCulture), ErpMapper.Months(item.BillingMonths).ToString(CultureInfo.InvariantCulture),
        ErpMapper.DateOrNull(item.ValidFrom)?.ToString("yyyy-MM-dd"), ErpMapper.DateOrNull(item.NextBilling)?.ToString("yyyy-MM-dd"), item.EndOfMonthBilling ? "L" : "");

    private static bool Valid(string id) => Guid.TryParse(id, out _);

    private static bool Same(string a, string b) => string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.Ordinal);

    private static void Set(string current, string value, Action<string> write, string what, List<string> changed)
    {
        if (Same(current, value))
            return;
        write((value ?? "").Trim());
        changed.Add(what);
    }
}
