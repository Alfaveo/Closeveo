namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;

public static class ErpSync
{
    public sealed class Result
    {
        public bool AlreadyExported;
        public int OrdersCreated;
        public int OffersCreated;
        public string Message = "";

        public string Summary = "";
    }

    public static Result ExportDeal(AppDatabase db, Deal deal, IErpAdapter erp, DateTime today, string deliveryApp = null, ErpTargetSpec target = null, ErpOperations.Options options = null)
    {
        if (deal == null)
            throw new BusinessException(App.Translations.Integrations.ThereDealExport);
        var company = deal.Company ?? throw new BusinessException(Texts.Format(App.Translations.Integrations.DealHasCompanyThereNothing, ErpMapper.DealLabel(deal)));
        var currency = CurrencyOf(deal.Product, Texts.Format(App.Translations.Integrations.SyncWhatDeal, ErpMapper.DealLabel(deal)));
        var system = erp.SystemName;
        var where = target?.Code ?? system;
        options ??= new ErpOperations.Options();
        var customers = ErpAdapters.Require<ICustomerSync>(erp, target);

        var items = db.DealItemSet.Where(i => i.Deal == deal).ToArray();
        var lines = items.Select(ErpMapper.Line).ToList();
        var pending = ErpMapper.ExportLines(lines).Where(l => ErpLedger.Find(db, system, ErpLedger.KindLine, l.LocalId) == null).ToList();
        pending = FilterLines(pending, options);
        var existing = ErpLedger.OfDeal(db, system, deal, ErpLedger.KindOrder).Concat(ErpLedger.OfDeal(db, system, deal, ErpLedger.KindOffer)).ToList();

        if (existing.Count > 0 && pending.Count == 0)
            return new Result
            {
                AlreadyExported = true,
                Message = Texts.Format(App.Translations.Integrations.SyncAlreadyIn, ErpMapper.DealLabel(deal), where, string.Join(", ", existing.Select(o => Label(o.ErpNumber, o.ErpId)))),
            };

        ErpMapper.RequirePriced(deal, FilterLines(lines, options));
        var priceRows = ErpMapper.CustomerPriceRows(lines);
        var catalogueApi = (erp.Capabilities & ErpCapabilities.CatalogueOut) != 0 ? erp as ICatalogueSync : null;
        var serviceIds = catalogueApi != null
            ? CatalogueServiceIds(db, system, priceRows.Concat(pending), currency)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        var documents = ErpMapper.DocumentGroups(pending);
        IOrderDocuments documentsApi = null;
        var capabilities = target ?? new ErpTargetSpec { Code = system, Adapter = ErpTargets.AdapterFlowErp };
        if (documents.Any(d => !d.Offer))
        {
            documentsApi = ErpAdapters.Require<IOrderDocuments>(erp, target);
            ErpAdapters.RequireCapability(capabilities, ErpCapabilities.Orders, App.Translations.Integrations.VerbCreateOrders);
        }
        if (documents.Any(d => d.Offer))
        {
            documentsApi = ErpAdapters.Require<IOrderDocuments>(erp, target);
            ErpAdapters.RequireCapability(capabilities, ErpCapabilities.Offers, App.Translations.Integrations.VerbCreateOffers);
        }
        var orders = documents.Where(d => !d.Offer).Select(d => ErpMapper.Order(deal, d, currency, today)).ToList();
        var offers = documents.Where(d => d.Offer).Select(d => ErpMapper.Offer(deal, d, currency, today)).ToList();
        var app = ErpDelivery.NormalizeApp(deliveryApp);
        foreach (var o in orders) o.DeliveryApp = app;
        foreach (var o in offers) o.DeliveryApp = app;

        var notes = new List<string>();
        var summary = new Dictionary<string, object>();
        var pricedFrom = ErpMapper.PricedFromNote(pending);
        if (pricedFrom != null)
            notes.Add(pricedFrom);
        EnsureCountry(db, company, notes);

        string customerListId = null;
        if (catalogueApi != null)
        {
            foreach (var pair in HandWrittenServices(db, catalogueApi, priceRows.Concat(pending), currency))
                serviceIds[pair.Key] = pair.Value;
            summary["services"] = serviceIds.Count;

            if (erp is IPriceListSync priceLists && (erp.Capabilities & ErpCapabilities.PriceListsOut) != 0)
            {
                var standardRow = ErpLedger.Find(db, system, ErpLedger.KindPriceList, ErpMapper.StandardPriceListKey(currency));
                var standard = ErpPriceSnapshot.Read(standardRow?.Detail);
                var standardListId = string.IsNullOrEmpty(standardRow?.ErpId) ? null : standardRow.ErpId;
                customerListId = PushCustomerPriceList(db, priceLists, company, deal, priceRows, standard, currency, standardListId, serviceIds);
            }
            WriteServiceIds(db, lines, currency, serviceIds);
        }
        else
            notes.Add(Texts.Format(App.Translations.Integrations.SyncNoCatalogue, where));

        var choice = ErpMapper.Contacts(deal, CompanyContacts(db, company));
        if (!string.IsNullOrEmpty(choice.Note))
            notes.Add(choice.Note);
        var companyData = ErpMapper.Company(company, choice.Approver, currency);
        if (string.IsNullOrWhiteSpace(companyData.Ico) && string.IsNullOrWhiteSpace(companyData.Vat))
            notes.Add(Texts.Format(App.Translations.Integrations.SyncNoIco, companyData.Name, system));

        var companyRow = ErpLedger.Find(db, system, ErpLedger.KindCompany, company.Id.ToString());
        var upsert = new ErpCustomerUpsert
        {
            ExternalId = ErpExternalId.Of(ErpLedger.KindCompany, company.Id.ToString()),
            Data = companyData,

            PriceListId = customerListId,
        };
        if (companyRow == null)
            upsert.Currency = currency;
        upsert.Establishments = Establishments.ForErp(db, company);

        var newContacts = new List<(Contact Local, ErpContactData Data)>();
        foreach (var (local, data) in choice.Contacts)
        {
            var row = ErpLedger.Find(db, system, ErpLedger.KindContact, local.Id.ToString());
            if (row != null)
                continue;
            newContacts.Add((local, data));
            upsert.Contacts.Add(new ErpContactUpsert { ExternalId = ErpExternalId.Of(ErpLedger.KindContact, local.Id.ToString()), Data = data, SetRoles = true });
        }

        var customer = customers.UpsertCustomer(upsert);
        notes.AddRange(customer.Notes);
        if (upsert.Establishments.Count > 0)
            summary["establishments"] = upsert.Establishments.Count;
        if (companyRow == null)
        {
            ErpLedger.Record(db, system, ErpLedger.KindCompany, company.Id.ToString(), customer.CompanyId, deal, company, fingerprint: companyData.Fingerprint());

            if (!customer.CompanyCreated)
                notes.Add(Texts.Format(App.Translations.Integrations.SyncLinkedExisting, companyData.Name, where));
            if (!customer.CompanyCreated && !string.IsNullOrEmpty(customer.PriceListId) && customer.PriceListId != upsert.PriceListId)
                notes.Add(Texts.Format(App.Translations.Integrations.SyncOwnPriceList, companyData.Name, where));
        }
        foreach (var (local, data) in newContacts)
            if (customer.ContactIds.TryGetValue(ErpExternalId.Of(ErpLedger.KindContact, local.Id.ToString()), out var contactId))
                ErpLedger.Record(db, system, ErpLedger.KindContact, local.Id.ToString(), contactId, deal, company, fingerprint: data.Fingerprint(), state: RolesText(data));
        if (company.ErpId != customer.CompanyId)
        {
            company.ErpId = customer.CompanyId;
            db.SaveChangesWithoutEventPropagation();
        }
        summary["companyId"] = customer.CompanyId;
        summary["contactsCreated"] = newContacts.Count;
        summary["priceListId"] = customerListId;

        var dealKey = deal.Id.ToString();
        var sale = ErpLedger.Find(db, system, ErpLedger.KindSale, dealKey);
        var created = new List<object>();
        foreach (var order in orders)
        {
            var orderKey = FreeKey(db, system, ErpLedger.KindOrder, $"{dealKey}:{order.GroupKey}");
            order.ExternalId = ErpExternalId.Of(ErpLedger.KindOrder, orderKey);
            order.SaleExternalId = ErpExternalId.Of(ErpLedger.KindSale, dealKey);

            var result = documentsApi.CreateOrder(customer.CompanyId, sale?.ErpId, order, serviceIds);
            if (sale == null)
                sale = ErpLedger.Record(db, system, ErpLedger.KindSale, dealKey, result.SaleId, deal, company, number: result.SaleNumber);

            ErpLedger.Record(db, system, ErpLedger.KindOrder, orderKey, result.OrderId, deal, company,
                number: result.OrderNumber, state: ErpOrderStatus.Confirmed, detail: string.Join(", ", order.Lines.Select(l => l.Name)));
            RecordLines(db, system, deal, company, order.Lines, result.LineIds, orderKey);
            created.Add(new { orderId = result.OrderId, invoiceOnCompletion = order.InvoiceOnCompletion, lines = order.Lines.Select(l => l.Name).ToList() });
        }
        foreach (var offer in offers)
        {
            var offerKey = FreeKey(db, system, ErpLedger.KindOffer, $"{dealKey}:{offer.GroupKey}");
            offer.ExternalId = ErpExternalId.Of(ErpLedger.KindOffer, offerKey);
            offer.SaleExternalId = ErpExternalId.Of(ErpLedger.KindSale, dealKey);

            var result = documentsApi.CreateOffer(customer.CompanyId, sale?.ErpId, offer, serviceIds);
            if (sale == null)
                sale = ErpLedger.Record(db, system, ErpLedger.KindSale, dealKey, result.SaleId, deal, company, number: result.SaleNumber);

            ErpLedger.Record(db, system, ErpLedger.KindOffer, offerKey, result.OfferId, deal, company,
                number: result.OfferNumber, state: ErpOfferStatus.New, detail: string.Join(", ", offer.Lines.Select(l => l.Name)));
            RecordLines(db, system, deal, company, offer.Lines, result.LineIds, offerKey);
            created.Add(new { offerId = result.OfferId, invoiceOnCompletion = offer.InvoiceOnCompletion, lines = offer.Lines.Select(l => l.Name).ToList() });
        }
        WriteDealIds(db, system, deal, sale, items);

        summary["saleId"] = sale?.ErpId;
        summary["documents"] = created;
        summary["deliveryApp"] = app;
        summary["needsApplication"] = ErpMapper.NeedsApplication(app, lines);
        summary["target"] = system;
        if (notes.Count > 0)
            summary["notes"] = notes;
        summary["exportedAt"] = DateTime.Now.ToString("s");

        var rates = pending.Count(ErpMapper.IsRate);
        var parts = new List<string>();
        if (orders.Count > 0)
            parts.Add(Texts.Format(App.Translations.Integrations.SyncConfirmedOrders, orders.Count));
        if (offers.Count > 0)
            parts.Add(Texts.Format(App.Translations.Integrations.SyncOffersNew, offers.Count, where));
        var message = parts.Count == 0
            ? Texts.Format(App.Translations.Integrations.SyncNothingOrdered, ErpMapper.DealLabel(deal), where)
            : Texts.Format(App.Translations.Integrations.SyncExported, ErpMapper.DealLabel(deal), where, string.Join(", ", parts), orders.Sum(o => o.Lines.Count) + offers.Sum(o => o.Lines.Count))
                + (rates > 0 ? Texts.Format(App.Translations.Integrations.SyncRatesZero, rates) : ".");
        if (notes.Count > 0)
            message += " " + Texts.Format(App.Translations.Integrations.AppNote, string.Join("; ", notes));

        return new Result { OrdersCreated = orders.Count, OffersCreated = offers.Count, Message = message, Summary = JsonSerializer.Serialize(summary) };
    }

    private static List<ErpDealLine> FilterLines(List<ErpDealLine> pending, ErpOperations.Options options)
    {
        if (options == null)
            return pending;
        var result = pending;
        if (options.Groups.Count > 0)
            result = result.Where(l => options.Groups.Contains(l.OrderGroup)).ToList();
        if (options.Document == "ORDER")
            result = result.Where(l => !l.AsOffer).ToList();
        else if (options.Document == "OFFER")
            result = result.Where(l => l.AsOffer).ToList();
        return result;
    }

    public static string PreviewExport(AppDatabase db, Deal deal, ErpTargetSpec target, DateTime today, ErpOperations.Options options)
    {
        var system = target.System;
        var items = db.DealItemSet.Where(i => i.Deal == deal).ToArray();
        var lines = items.Select(ErpMapper.Line).ToList();
        var pending = FilterLines(ErpMapper.ExportLines(lines).Where(l => ErpLedger.Find(db, system, ErpLedger.KindLine, l.LocalId) == null).ToList(), options);
        var existing = ErpLedger.OfDeal(db, system, deal, ErpLedger.KindOrder).Concat(ErpLedger.OfDeal(db, system, deal, ErpLedger.KindOffer)).ToList();
        if (existing.Count > 0 && pending.Count == 0)
            return Texts.Format(App.Translations.Integrations.SyncPreviewAlready, target.Label, existing.Count);
        ErpMapper.RequirePriced(deal, FilterLines(lines, options));
        if (target.Can(ErpCapabilities.CatalogueOut))
            CatalogueServiceIds(db, system, ErpMapper.CustomerPriceRows(lines).Concat(pending), ProductSettings.CurrencyCode(deal.Product));
        var documents = ErpMapper.DocumentGroups(pending);
        var orders = documents.Count(d => !d.Offer);
        var offers = documents.Count(d => d.Offer);
        var rates = pending.Count(ErpMapper.IsRate);
        var company = ErpLedger.Find(db, system, ErpLedger.KindCompany, deal.Company?.Id.ToString() ?? "") == null ? Texts.Format(App.Translations.Integrations.SyncPreviewCreateCustomer, deal.Company?.Name) : Texts.Format(App.Translations.Integrations.SyncPreviewReuseCustomer, deal.Company?.Name);
        var parts = new List<string> { company };
        if (target.Can(ErpCapabilities.CatalogueOut))
            parts.Add(App.Translations.Integrations.SyncPreviewUpdateCatalogue);
        if (orders > 0)
            parts.Add(Texts.Format(App.Translations.Integrations.SyncPreviewCreateOrders, orders));
        if (offers > 0)
            parts.Add(Texts.Format(App.Translations.Integrations.SyncPreviewCreateOffers, offers));
        if (orders + offers == 0)
            parts.Add(App.Translations.Integrations.SyncPreviewNoOrder);

        var notes = new List<string>();
        var pricedFrom = ErpMapper.PricedFromNote(pending);
        if (pricedFrom != null)
            notes.Add(pricedFrom);
        if (deal.Company != null)
        {
            var choice = ErpMapper.Contacts(deal, CompanyContacts(db, deal.Company));
            if (!string.IsNullOrEmpty(choice.Note))
                notes.Add(choice.Note);
        }
        return Texts.Format(App.Translations.Integrations.SyncPreviewWill, string.Join(", ", parts), target.Label, pending.Count)
            + (rates > 0 ? Texts.Format(App.Translations.Integrations.SyncPreviewRates, rates) : "") + $": {string.Join(", ", pending.Select(l => l.Name))}."
            + (notes.Count > 0 ? " " + Texts.Format(App.Translations.Integrations.AppNote, string.Join("; ", notes)) : "");
    }

    private static string EnsureCountry(AppDatabase db, Company company, List<string> notes)
    {
        var known = ErpMapper.NormalizeCountry(company.Country);
        if (known != null)
            return known;
        var derived = ErpMapper.DerivedCountry(company)
            ?? throw new BusinessException(Texts.Format(App.Translations.Integrations.CountryKnownFillCountryCompany, company.Name));
        company.Country = derived;
        db.SaveChangesWithoutEventPropagation();
        notes.Add(Texts.Format(string.IsNullOrWhiteSpace(company.VAT) ? App.Translations.Integrations.SyncCountryFromIco : App.Translations.Integrations.SyncCountryFromVat, company.Name, derived));
        return derived;
    }

    private static void RecordLines(AppDatabase db, string system, Deal deal, Company company, List<ErpOrderLine> lines, List<string> erpIds, string documentKey)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var lineId = i < erpIds.Count ? erpIds[i] : "";
            ErpLedger.Record(db, system, ErpLedger.KindLine, lines[i].LocalId, lineId, deal, company, code: lines[i].ServiceKey, number: documentKey);
        }
    }

    public static void WriteDealIds(AppDatabase db, string system, Deal deal, ErpLink sale, IEnumerable<DealItem> items)
    {
        var changed = false;
        if (sale != null && !string.IsNullOrEmpty(sale.ErpId) && deal.ErpId != sale.ErpId)
        {
            deal.ErpId = sale.ErpId;
            changed = true;
        }
        foreach (var item in items)
        {
            var line = ErpLedger.Find(db, system, ErpLedger.KindLine, item.Id.ToString());
            if (line != null && !string.IsNullOrEmpty(line.ErpId) && item.ErpId != line.ErpId)
            {
                item.ErpId = line.ErpId;
                changed = true;
            }
        }
        if (changed)
            db.SaveChangesWithoutEventPropagation();
    }

    public static Result SyncCompany(AppDatabase db, Company company, IErpAdapter erp)
    {
        if (company == null)
            throw new BusinessException(App.Translations.Integrations.ThereCompanySync);
        var system = erp.SystemName;
        var customers = ErpAdapters.Require<ICustomerSync>(erp);
        var row = ErpLedger.Find(db, system, ErpLedger.KindCompany, company.Id.ToString())
            ?? throw new BusinessException(Texts.Format(App.Translations.Integrations.YetGetsThereExportFirst, company.Name, system));

        var lastDeal = ErpLedger.OfCompany(db, system, company, ErpLedger.KindSale)
            .Where(s => s.Deal != null).OrderByDescending(s => s.SyncedAt).Select(s => s.Deal).FirstOrDefault();
        var choice = ErpMapper.Contacts(CompanyContacts(db, company), lastDeal?.Contact);
        var changes = new List<string>();

        var companyData = ErpMapper.Company(company, choice.Approver, ProductSettings.CurrencyCode(lastDeal?.Product));
        var companyChanged = row.Fingerprint != companyData.Fingerprint();
        var upsert = new ErpCustomerUpsert
        {
            ExternalId = ErpExternalId.Of(ErpLedger.KindCompany, company.Id.ToString()),
            Data = companyData,
            UpdateExisting = companyChanged,
        };
        if (companyChanged)
            changes.Add(App.Translations.Integrations.SyncCompanyDetails);
        upsert.Establishments = Establishments.ForErp(db, company);

        var contactRecords = new List<(string LocalId, ErpContactData Data)>();
        var chosen = new HashSet<string>();
        foreach (var (local, data) in choice.Contacts)
        {
            chosen.Add(local.Id.ToString());
            var contactRow = ErpLedger.Find(db, system, ErpLedger.KindContact, local.Id.ToString());
            if (contactRow != null && contactRow.Fingerprint == data.Fingerprint())
                continue;
            upsert.Contacts.Add(new ErpContactUpsert
            {
                ExternalId = ErpExternalId.Of(ErpLedger.KindContact, local.Id.ToString()),
                ErpId = contactRow?.ErpId,
                Data = data,
                UpdateExisting = true,
                SetRoles = true,
            });
            contactRecords.Add((local.Id.ToString(), data));
            changes.Add(Texts.Format(contactRow == null ? App.Translations.Integrations.SyncNewContact : App.Translations.Integrations.SyncContact, data.Name));
        }

        var formers = ErpLedger.OfCompany(db, system, company, ErpLedger.KindContact)
            .Where(c => !chosen.Contains(c.LocalId) && !string.IsNullOrEmpty(c.State) && c.State != "DISABLED").ToList();
        foreach (var former in formers)
        {
            upsert.Contacts.Add(new ErpContactUpsert
            {
                ExternalId = ErpExternalId.Of(ErpLedger.KindContact, former.LocalId),
                ErpId = former.ErpId,
                Data = new ErpContactData(),
                SetRoles = true,
            });
            var local = Guid.TryParse(former.LocalId, out var contactId) ? db.ContactSet.FirstOrDefault(c => c.Id == contactId) : null;
            changes.Add(Texts.Format(App.Translations.Integrations.SyncRolesRemoved, local != null ? ErpMapper.FullName(local) : App.Translations.Integrations.SyncFormerContact));
        }

        if (changes.Count == 0)
            return new Result { Message = Texts.Format(App.Translations.Integrations.SyncCompanyUpToDate, company.Name, system) };

        var result = customers.UpsertCustomer(upsert);
        if (result.Notes.Count > 0)
            changes.AddRange(result.Notes);
        if (companyChanged)
            ErpLedger.Record(db, system, ErpLedger.KindCompany, company.Id.ToString(), result.CompanyId, company: company, fingerprint: companyData.Fingerprint());
        foreach (var (localId, data) in contactRecords)
            if (result.ContactIds.TryGetValue(ErpExternalId.Of(ErpLedger.KindContact, localId), out var id))
                ErpLedger.Record(db, system, ErpLedger.KindContact, localId, id, company: company, fingerprint: data.Fingerprint(), state: RolesText(data));
        foreach (var former in formers)
        {

            var local = Guid.TryParse(former.LocalId, out var contactId) ? db.ContactSet.FirstOrDefault(c => c.Id == contactId) : null;
            ErpLedger.Record(db, system, ErpLedger.KindContact, former.LocalId, former.ErpId, state: "",
                fingerprint: local != null ? ErpMapper.Contact(local, false, false).Fingerprint() : "");
        }

        return new Result
        {
            Message = Texts.Format(App.Translations.Integrations.SyncCompanySynced, company.Name, system, string.Join(", ", changes))
                + (string.IsNullOrEmpty(choice.Note) ? "" : " " + Texts.Format(App.Translations.Integrations.AppNote, choice.Note)),
        };
    }

    public static bool HasOpenOrders(AppDatabase db, Deal deal, string system) =>
        deal != null && ErpLedger.OfDeal(db, system, deal, ErpLedger.KindOrder).Any(o => !ErpOrderStatus.IsFinal(o.State));

    public static Result CancelDeal(AppDatabase db, Deal deal, IErpAdapter erp)
    {
        var system = erp.SystemName;
        var documents = ErpAdapters.Require<IOrderDocuments>(erp);
        var open = ErpLedger.OfDeal(db, system, deal, ErpLedger.KindOrder).Where(o => !ErpOrderStatus.IsFinal(o.State)).ToList();
        if (open.Count == 0)
            return new Result { Message = Texts.Format(App.Translations.Integrations.SyncNothingToCancel, ErpMapper.DealLabel(deal), system) };

        var cancelled = new List<string>();
        foreach (var order in open)
        {
            var label = Label(order.ErpNumber, order.ErpId);
            documents.CancelOrder(order.ErpId, label);
            ErpLedger.Record(db, system, ErpLedger.KindOrder, order.LocalId, order.ErpId, state: ErpOrderStatus.Cancelled);
            cancelled.Add(label);
        }

        ErpNotes.Add(db, deal, Texts.Format(App.Translations.Integrations.SyncCancelledTitle, system, cancelled.Count),
            Texts.Format(App.Translations.Integrations.SyncCancelledText, system, string.Join(", ", cancelled)),
            needsAttention: false);

        return new Result { Message = Texts.Format(App.Translations.Integrations.SyncCancelled, ErpMapper.DealLabel(deal), cancelled.Count, system, string.Join(", ", cancelled)) };
    }

    public static Result PublishPriceList(AppDatabase db, Product product, IErpAdapter erp) =>
        throw new BusinessException(App.Translations.Integrations.SyncCatalogueFromErp);

    private static string CurrencyOf(Product product, string what)
    {
        var code = ProductSettings.CurrencyCode(product);
        if (string.IsNullOrWhiteSpace(code))
            throw new BusinessException(product == null
                ? Texts.Format(App.Translations.Integrations.SyncNoProduct, what)
                : Texts.Format(App.Translations.Integrations.SyncNoCurrency, product.Name, what));
        return code.Trim().ToUpperInvariant();
    }

    private static List<Contact> CompanyContacts(AppDatabase db, Company company) =>
        db.ContactSet.Where(c => c.Company == company).ToList();

    private static void WriteServiceIds(AppDatabase db, IEnumerable<ErpDealLine> lines, string currency, Dictionary<string, string> serviceIds)
    {
        var changed = false;
        foreach (var line in lines.Where(l => l.PriceItemId != null))
        {
            if (!serviceIds.TryGetValue(ErpMapper.ServiceKey(line, currency), out var id) || !Guid.TryParse(line.PriceItemId, out var itemId))
                continue;
            var item = db.PriceItemSet.FirstOrDefault(i => i.Id == itemId);
            if (item != null && item.ErpId != id)
            {
                item.ErpId = id;
                changed = true;
            }
        }
        if (changed)
            db.SaveChangesWithoutEventPropagation();
    }

    private static Dictionary<string, string> CatalogueServiceIds(AppDatabase db, string system, IEnumerable<ErpDealLine> lines, string currency)
    {
        string ServiceOf(string priceItemId)
        {
            var item = Guid.TryParse(priceItemId, out var id) ? db.PriceItemSet.FirstOrDefault(i => i.Id == id) : null;
            return !string.IsNullOrWhiteSpace(item?.ErpId) ? item.ErpId : ErpLedger.Find(db, system, ErpLedger.KindService, "PI:" + priceItemId)?.ErpId;
        }
        var (ids, missing) = ErpMapper.CatalogueServiceIds(lines, currency, ServiceOf);
        if (missing.Count > 0)
            throw new BusinessException(Texts.Format(App.Translations.Integrations.SyncItemWithoutService, string.Join("', '", missing)));
        return ids;
    }

    private static Dictionary<string, string> HandWrittenServices(AppDatabase db, ICatalogueSync erp, IEnumerable<ErpDealLine> lines, string currency)
    {
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var toSend = new List<ErpServiceData>();
        foreach (var service in ErpMapper.HandWrittenServices(lines, currency))
        {
            var row = ErpLedger.Find(db, erp.SystemName, ErpLedger.KindService, service.Key);
            if (!string.IsNullOrEmpty(row?.ErpId))
                ids[service.Key] = row.ErpId;
            else
                toSend.Add(service);
        }
        if (toSend.Count == 0)
            return ids;

        var sent = erp.UpsertServices(toSend, updateExisting: false);
        foreach (var service in toSend)
        {
            ErpLedger.Record(db, erp.SystemName, ErpLedger.KindService, service.Key, sent[service.Key], code: service.Code, fingerprint: service.Fingerprint(), detail: service.Name);
            ids[service.Key] = sent[service.Key];
        }
        return ids;
    }

    private static string PushCustomerPriceList(AppDatabase db, IPriceListSync erp, Company company, Deal deal, IReadOnlyList<ErpDealLine> priceRows,
        IReadOnlyDictionary<string, decimal> standard, string currency, string originId, Dictionary<string, string> serviceIds)
    {
        var key = ErpMapper.CustomerPriceListKey(company, currency);
        var row = ErpLedger.Find(db, erp.SystemName, ErpLedger.KindPriceList, key);
        var legacy = row != null && originId != null && row.Fingerprint != originId;
        var rows = ErpMapper.ExceptionRows(priceRows
            .Where(l => serviceIds.ContainsKey(ErpMapper.ServiceKey(l, currency)))
            .GroupBy(l => serviceIds[ErpMapper.ServiceKey(l, currency)])
            .Select(g => new ErpPriceRow { ServiceId = g.Key, Name = g.First().Name, Price = ErpMapper.UnitPrice(g.First()) }), standard);

        if (rows.Count == 0)
            return null;

        var name = ErpMapper.CustomerPriceListName(company, currency);
        string Create()
        {
            var id = erp.CreatePriceList(new ErpPriceListData { ExternalId = ErpExternalId.Of(ErpLedger.KindPriceList, key), Name = name, OriginId = originId, CurrencyCode = currency, Rows = rows });
            ErpLedger.Record(db, erp.SystemName, ErpLedger.KindPriceList, key, id, deal, company, code: currency, number: name, fingerprint: originId ?? "",
                detail: ErpPriceSnapshot.Write(rows.Select(r => (r.ServiceId, r.Price))));
            return id;
        }
        if (row == null || legacy)
            return Create();

        var known = ErpPriceSnapshot.Read(row.Detail);
        var changed = rows.Where(r => !known.TryGetValue(r.ServiceId, out var price) || price != r.Price).ToList();
        if (changed.Count == 0)
            return row.ErpId;

        try
        {
            erp.MergePriceList(row.ErpId, new ErpPriceListData { Name = name, OriginId = originId, CurrencyCode = currency, Rows = changed });
        }
        catch (Exception)
        {

            return Create();
        }
        foreach (var r in changed)
            known[r.ServiceId] = r.Price;
        ErpLedger.Record(db, erp.SystemName, ErpLedger.KindPriceList, key, row.ErpId, deal, company, fingerprint: originId ?? row.Fingerprint,
            detail: ErpPriceSnapshot.Write(known.Select(k => (k.Key, k.Value))));
        return row.ErpId;
    }

    private static string FreeKey(AppDatabase db, string system, string kind, string key)
    {
        if (ErpLedger.Find(db, system, kind, key) == null)
            return key;
        for (var n = 2; ; n++)
            if (ErpLedger.Find(db, system, kind, $"{key}:{n}") == null)
                return $"{key}:{n}";
    }

    public static string RolesText(ErpContactData data) => ContactRoles.Text(data?.Roles);

    private static string Label(string number, string id) => string.IsNullOrWhiteSpace(number) ? id : number;

    public static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    private const int MaxPayloadChars = 20000;

    public static Action<ErpApiCall> HistoryWriter(AppDatabase db, Deal deal, Activity audit, string source, string reference = null) => call =>
    {
        try
        {
            var payload = JsonSerializer.Serialize(new { request = call.Request, response = call.Response, error = call.Error, durationMs = call.DurationMs });
            if (payload.Length > MaxPayloadChars)
                payload = payload.Substring(0, MaxPayloadChars) + "…(truncated)";

            var label = deal?.DealNumber ?? reference ?? "";
            var row = db.WebhookHistorySet.Add(new WebhookHistory
            {
                Source = source ?? "",
                ExternalId = call.ErpId ?? "",
                EventType = call.Operation ?? "",
                Name = $"{label} {call.Target}".Trim(),
                Payload = payload,
                ClientReferenceId = label,
                ReceivedAt = DateTime.Now,
                State = call.Error == null ? "OK" : WebhookLog.Error(call.Error),
            });
            if (audit != null)
                row.ParsedActivity = audit;
            db.SaveChangesWithoutEventPropagation();
        }
        catch (Exception ex)
        {
            App.Log.Warning($"ErpSync: could not write the {call.Operation} call into WebhookHistory: {ex.Message}");
        }
    };
}

public static class ErpNotes
{
    public static Activity Add(AppDatabase db, Deal deal, string title, string text, bool needsAttention)
    {
        if (deal == null)
            return null;
        try
        {
            var note = db.ActivitySet.Add(new Activity
            {
                Name = title ?? "",
                Description = WebUtility.HtmlEncode(text ?? ""),
                Type = ActivityType.Note,
                ActivityState = ActivityState.NEW,
                Deal = deal,
                Contact = deal.Contact,
                AssignedTo = UserUtils.OwnerOrAdministrator(db, deal),
                PlannedTo = DateTime.Now,
            });

            db.SaveChangesWithoutEventPropagation();

            if (!needsAttention && note.CanChangeState(ActivityState.CLOSE))
            {
                note.ActivityState = ActivityState.CLOSE;
                db.SaveChangesWithoutEventPropagation();
            }
            return note;
        }
        catch (Exception ex)
        {
            App.Log.Warning($"ErpNotes: could not write '{title}' on deal '{deal.DealNumber}': {ex.Message}");
            return null;
        }
    }
}
