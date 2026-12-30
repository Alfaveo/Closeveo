namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

public sealed class ErpDealLine
{
    public string LocalId;

    public string PriceItemId;

    public string TierId;
    public string ProductName;
    public string TierName;
    public string Name;
    public string Description;
    public string Type;
    public decimal Price;
    public decimal From;
    public long Count;
    public bool Recurring;
    public bool Optional;
    public long OrderGroup;
    public long Order;
    public DateTime? ValidFrom;
    public DateTime? NextBilling;
    public bool EndOfMonthBilling;

    public int BillingMonths = 1;

    public decimal? CatalogUnitPrice;

    public bool AsOffer;

    public bool InvoiceOnCompletion;

    public string Unit;

    public string Delivery;
}

public sealed class ErpDocumentGroup
{
    public bool Offer;

    public string GroupKey;
    public bool InvoiceOnCompletion;
    public List<ErpDealLine> Lines = new List<ErpDealLine>();
}

public static class ErpMapper
{
    public const string ServiceCodePrefix = "CRM-";
    private const int MaxSlugLength = 40;
    private const int MaxItemSlugLength = 24;

    public static string DealLabel(Deal deal) => !string.IsNullOrWhiteSpace(deal?.DealNumber) ? deal.DealNumber.Trim() : (deal?.Name ?? "").Trim();

    public static ErpCompanyData Company(Company source, Contact approver, string currency = null)
    {
        var country = CountryCode(source, currency);
        return new ErpCompanyData
        {
            Country = country,
            Language = Language(country, currency),
            PaymentDueDays = source == null || source.PaymentDueDays <= 0 ? (int?)null : (int)source.PaymentDueDays,
            Name = Trim(source?.Name),
            Ico = Trim(source?.ICO),
            Vat = Trim(source?.VAT),
            Email = Trim(approver?.Email),
            Phone = Trim(approver?.Phone),
            Street = StreetLine(source),
            City = Trim(source?.City),
            Zip = Trim(source?.ZIP),
        };
    }

    public static string CountryCode(Company source, string currency) => NormalizeCountry(source?.Country) ?? DerivedCountry(source);

    public static string DerivedCountry(Company source) => DerivedCountry(source?.VAT, source?.ICO, source?.ZIP);

    public static string DerivedCountry(string vatId, string icoNumber, string zipCode)
    {
        var vat = Trim(vatId).ToUpperInvariant().Replace(" ", "");
        if (vat.Length >= 2 && char.IsLetter(vat[0]) && char.IsLetter(vat[1]))
        {
            var prefix = vat.Substring(0, 2);
            return prefix == "EL" ? "GR" : prefix;
        }

        var ico = Trim(icoNumber).Replace(" ", "");
        var zip = Trim(zipCode).Replace(" ", "");
        if (ico.Length == 8 && ico.All(char.IsDigit) && zip.Length == 5 && zip.All(char.IsDigit))
            return zip[0] >= '1' && zip[0] <= '7' ? "CZ" : "SK";
        return null;
    }

    private static readonly Dictionary<string, string> CountryNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["CZ"] = "CZ",
        ["CZE"] = "CZ",
        ["ČR"] = "CZ",
        ["CR"] = "CZ",
        ["Česko"] = "CZ",
        ["Česká republika"] = "CZ",
        ["Czech Republic"] = "CZ",
        ["Czechia"] = "CZ",
        ["SK"] = "SK",
        ["SVK"] = "SK",
        ["Slovensko"] = "SK",
        ["Slovakia"] = "SK",
        ["Slovenská republika"] = "SK",
        ["DE"] = "DE",
        ["Německo"] = "DE",
        ["Germany"] = "DE",
        ["Deutschland"] = "DE",
        ["AT"] = "AT",
        ["Rakousko"] = "AT",
        ["Austria"] = "AT",
        ["Österreich"] = "AT",
        ["PL"] = "PL",
        ["Polsko"] = "PL",
        ["Poland"] = "PL",
        ["HU"] = "HU",
        ["Maďarsko"] = "HU",
        ["Hungary"] = "HU",
        ["GB"] = "GB",
        ["UK"] = "GB",
        ["Velká Británie"] = "GB",
        ["United Kingdom"] = "GB",
        ["England"] = "GB",
        ["US"] = "US",
        ["USA"] = "US",
        ["United States"] = "US",
        ["CH"] = "CH",
        ["Švýcarsko"] = "CH",
        ["Switzerland"] = "CH",
    };

    public static string NormalizeCountry(string text)
    {
        var value = Trim(text);
        if (value.Length == 0)
            return null;
        if (CountryNames.TryGetValue(value, out var code))
            return code;

        return value.Length == 2 && char.IsLetter(value[0]) && char.IsLetter(value[1]) ? value.ToUpperInvariant() : null;
    }

    public static string Language(string country, string currency)
    {
        switch (country)
        {
            case "CZ": case "SK": return "CZ";
            case "DE": case "AT": case "CH": case "LI": return "DE";
            case null: return Trim(currency).ToUpperInvariant() == "CZK" || Trim(currency).Length == 0 ? "CZ" : "EN";
            default: return "EN";
        }
    }

    public static string StreetLine(Company source)
    {
        var street = Trim(source?.Street);
        var number = Trim(source?.HomeNumber);
        if (string.IsNullOrEmpty(street))
            return string.IsNullOrEmpty(number) ? Trim(source?.Adress) : number;
        return string.IsNullOrEmpty(number) ? street : $"{street} {number}";
    }

    public sealed class ContactChoice
    {
        public List<(Contact Local, ErpContactData Data)> Contacts = new List<(Contact, ErpContactData)>();
        public Contact Approver;

        public string Note = "";
    }

    public static ContactChoice Contacts(Deal deal, IEnumerable<Contact> companyContacts)
    {
        var choice = Contacts(companyContacts, deal?.Contact);
        foreach (var row in DealContacts.ForErp(deal))
        {
            if (row.Contact == null || !HasName(row.Contact) || choice.Contacts.Any(c => c.Local.Id == row.Contact.Id))
                continue;
            choice.Contacts.Add((row.Contact, Contact(row.Contact, new string[0])));
        }
        return choice;
    }

    public static ContactChoice Contacts(IEnumerable<Contact> companyContacts, Contact dealContact)
    {
        var all = (companyContacts ?? Enumerable.Empty<Contact>()).Where(c => c != null && HasName(c)).ToList();
        if (dealContact != null && HasName(dealContact) && !all.Any(c => c.Id == dealContact.Id))
            all.Add(dealContact);

        all = all.GroupBy(c => c.Id).Select(g => g.First()).ToList();
        var choice = new ContactChoice();
        var notes = new List<string>();
        var roles = all.ToDictionary(c => c.Id, c => ContactRoles.Of(c));

        var approvers = all.Where(c => roles[c.Id].Contains(ContactRoles.Approver) || roles[c.Id].Contains(ContactRoles.Owner)).ToList();
        if (approvers.Count == 0 && dealContact != null && HasName(dealContact))
        {
            roles[dealContact.Id].Add(ContactRoles.Approver);
            approvers.Add(dealContact);
            notes.Add(Texts.Format(App.Translations.Contacts.RolesNoteDealContactApproves, FullName(dealContact)));
        }

        if (approvers.Count == 0)
            notes.Add(App.Translations.Contacts.RolesNoteNobodyApproves);

        var billing = all.Where(c => roles[c.Id].Contains(ContactRoles.Billing) || roles[c.Id].Contains(ContactRoles.Accountant)).ToList();
        if (billing.Count == 0 && approvers.Count > 0)
        {
            foreach (var a in approvers)
                roles[a.Id].Add(ContactRoles.Billing);
            notes.Add(App.Translations.Contacts.RolesNoteApproverGetsInvoices);
        }

        foreach (var contact in approvers.Concat(all).Where(c => roles[c.Id].Count > 0).GroupBy(c => c.Id).Select(g => g.First()))
            choice.Contacts.Add((contact, Contact(contact, roles[contact.Id])));

        choice.Approver = ContactRoles.ApprovalContact(choice.Contacts.Select(c => c.Local), c => roles[c.Id]);
        choice.Note = string.Join("; ", notes);
        return choice;
    }

    public static ErpContactData Contact(Contact contact, bool billing, bool approver) => new ErpContactData
    {

        Name = FullName(contact),
        Title = Trim(contact?.Role),
        Email = Trim(contact?.Email),
        Phone = Trim(contact?.Phone),
        Billing = billing,
        Approver = approver,
    };

    public static ErpContactData Contact(Contact contact, IEnumerable<string> roles) => new ErpContactData
    {
        Name = FullName(contact),
        Title = Trim(contact?.Role),
        Email = Trim(contact?.Email),
        Phone = Trim(contact?.Phone),
        Roles = ContactRoles.Normalize(roles),
        EstablishmentExternalId = Establishments.ExternalIdOfContact(contact),
    };

    public static ErpEstablishmentData Establishment(Establishment e) => new ErpEstablishmentData
    {
        ExternalId = ErpExternalId.Of(Establishments.LedgerKind, e.Id.ToString()),
        Name = Trim(e.Name),
        Street = Trim(e.Street),
        City = Trim(e.City),
        Zip = Trim(e.ZIP),
        Country = NormalizeCountry(e.Country),
        BillingCompanyExternalId = e.Company == null ? null : ErpExternalId.Of(ErpLedger.KindCompany, e.Company.Id.ToString()),
        Type = Trim(e.Type),
        Active = !e.Closed,
    };

    public static string FullName(Contact contact) => Trim($"{Trim(contact?.Name)} {Trim(contact?.Surname)}");

    public static (string Name, string Surname) SplitName(string fullName) => InquiryUtils.SplitPersonName(Trim(fullName));

    private static bool HasName(Contact c) => !string.IsNullOrEmpty(FullName(c));

    public static ErpDealLine Line(DealItem item) => new ErpDealLine
    {
        LocalId = item.Id.ToString(),
        PriceItemId = item.PriceItem?.Id.ToString(),
        TierId = item.PriceItem?.PriceTier?.Id.ToString(),
        ProductName = Trim(item.PriceItem?.PriceTier?.Product?.Name),
        TierName = Trim(item.PriceItem?.PriceTier?.Name),
        Name = Trim(item.Name),
        Description = Trim(item.Description),
        Type = item.PriceItemType?.Code,
        Price = item.Price,
        From = item.From,
        Count = item.Count,
        Recurring = item.Recurring,
        Optional = item.Optional,
        OrderGroup = item.OrderGroup,
        Order = item.Order,
        ValidFrom = DateOrNull(item.ValidFrom),
        NextBilling = DateOrNull(item.NextBilling),
        EndOfMonthBilling = item.EndOfMonthBilling,
        BillingMonths = Months(item.BillingMonths),
        CatalogUnitPrice = item.PriceItem == null ? (decimal?)null
            : UnitPrice(item.PriceItem.PriceItemType?.Code, item.PriceItem.Price, item.PriceItem.From),
        AsOffer = item.ErpAsOffer,
        InvoiceOnCompletion = item.InvoiceOnCompletion,
        Unit = Trim(item.Unit),
        Delivery = ErpDelivery.KindOf(SafeKind(() => item.DeliveryKind)),
    };

    private static DeliveryKind SafeKind(Func<DeliveryKind> read) { try { return read(); } catch (Exception) { return null; } }

    public static ErpDealLine Line(PriceItem item) => new ErpDealLine
    {
        LocalId = item.Id.ToString(),
        PriceItemId = item.Id.ToString(),
        TierId = item.PriceTier?.Id.ToString(),
        ProductName = Trim(item.PriceTier?.Product?.Name),
        TierName = Trim(item.PriceTier?.Name),
        Name = Trim(item.Name),
        Description = Trim(item.Description),
        Type = item.PriceItemType?.Code,
        Price = item.Price,
        From = item.From,
        Count = item.Count,
        Recurring = item.Recurring,
        Optional = item.Optional,
        OrderGroup = item.OrderGroup,
        Order = item.Order,
        BillingMonths = Months(item.BillingMonths),
        CatalogUnitPrice = UnitPrice(item.PriceItemType?.Code, item.Price, item.From),
        AsOffer = item.ErpAsOffer,
        InvoiceOnCompletion = item.InvoiceOnCompletion,
        Unit = Trim(item.Unit),
        Delivery = ErpDelivery.KindOf(SafeKind(() => item.DeliveryKind)),
    };

    public static string DeliveryOf(ErpDealLine line)
    {
        var value = Trim(line?.Delivery).ToUpperInvariant();
        return ErpDelivery.IsKind(value) ? value : ErpDelivery.None;
    }

    public static string WireDeliveryOf(ErpDealLine line)
    {
        var kind = DeliveryOf(line);
        return kind == ErpDelivery.None || kind == ErpDelivery.Rate ? null : kind;
    }

    public static bool NeedsApplication(string effectiveDeliveryApp, IEnumerable<ErpDealLine> lines)
    {
        if (string.Equals(Trim(effectiveDeliveryApp), ErpDelivery.AppMakej, StringComparison.OrdinalIgnoreCase))
            return true;
        return OrderedLines(lines).Any(l => DeliveryOf(l) != ErpDelivery.None);
    }

    public static int Months(long value) => value == 3 || value == 6 || value == 12 ? (int)value : 1;

    public static decimal PeriodPrice(ErpDealLine line) => UnitPrice(line) * (line.Recurring ? line.BillingMonths : 1);

    public static DateTime? DateOrNull(DateTime? value) => value.HasValue && value.Value.Year > 1900 ? value.Value.Date : (DateTime?)null;

    public static decimal UnitPrice(string type, decimal price, decimal from) =>
        type == PriceItemTypeCodes.Band && from > 0m ? from : price;

    public static decimal UnitPrice(ErpDealLine line) => UnitPrice(line.Type, line.Price, line.From);

    public static decimal Quantity(ErpDealLine line) => IsRate(line) ? 0m : line.Count > 0 ? line.Count : 1;

    public static bool IsOrdered(ErpDealLine line) =>
        line != null && !string.IsNullOrWhiteSpace(line.Name) && !line.Optional && UnitPrice(line) > 0 && !IsRate(line);

    public static IReadOnlyList<ErpDealLine> OrderedLines(IEnumerable<ErpDealLine> lines) =>
        (lines ?? Enumerable.Empty<ErpDealLine>()).Where(IsOrdered).OrderBy(l => l.Order).ThenBy(l => l.Name).ToList();

    public static bool IsRate(ErpDealLine line) =>
        line != null && !string.IsNullOrWhiteSpace(line.Name) && !line.Optional && !line.Recurring && UnitPrice(line) > 0
        && (DeliveryOf(line) == ErpDelivery.Rate || (line.Type == PriceItemTypeCodes.Unit && line.Count == 0));

    public static IReadOnlyList<ErpDealLine> UnpricedLines(IEnumerable<ErpDealLine> lines) =>
        (lines ?? Enumerable.Empty<ErpDealLine>())
            .Where(l => l != null && !string.IsNullOrWhiteSpace(l.Name) && !l.Optional
                && l.Type == PriceItemTypeCodes.Custom && UnitPrice(l) <= 0)
            .OrderBy(l => l.Order).ThenBy(l => l.Name).ToList();

    public static void RequirePriced(Deal deal, IEnumerable<ErpDealLine> lines)
    {
        var unpriced = UnpricedLines(lines);
        if (unpriced.Count == 0)
            return;
        var names = string.Join(", ", unpriced.Select(l => $"'{Trim(l.Name)}'"));
        throw new BusinessException(Texts.Format(App.Translations.Integrations.MapUnpriced, DealLabel(deal), names));
    }

    public static IReadOnlyList<ErpDealLine> PricedFromAsOrder(IEnumerable<ErpDealLine> lines) =>
        (lines ?? Enumerable.Empty<ErpDealLine>())
            .Where(l => IsOrdered(l) && !l.Recurring && !l.AsOffer && (l.Type == PriceItemTypeCodes.From || l.Type == PriceItemTypeCodes.Band))
            .OrderBy(l => l.Order).ThenBy(l => l.Name).ToList();

    public static string PricedFromNote(IEnumerable<ErpDealLine> lines)
    {
        var from = PricedFromAsOrder(lines);
        return from.Count == 0 ? null
            : $"{string.Join(", ", from.Select(l => $"'{Trim(l.Name)}'"))} {(from.Count == 1 ? "is" : "are")} priced \"from\" but "
                + $"{(from.Count == 1 ? "goes" : "go")} as a confirmed order at that price - mark {(from.Count == 1 ? "it" : "them")} "
                + "ERP as offer unless the price is agreed";
    }

    public static IReadOnlyList<ErpDealLine> ExportLines(IEnumerable<ErpDealLine> lines) =>
        (lines ?? Enumerable.Empty<ErpDealLine>()).Where(l => IsOrdered(l) || IsRate(l)).OrderBy(l => l.Order).ThenBy(l => l.Name).ToList();

    public static IReadOnlyList<ErpDocumentGroup> DocumentGroups(IEnumerable<ErpDealLine> exportLines)
    {
        var groups = (exportLines ?? Enumerable.Empty<ErpDealLine>())
            .GroupBy(l => (l.AsOffer, Key: GroupKey(l)))
            .Select(g => new ErpDocumentGroup { Offer = g.Key.AsOffer, GroupKey = g.Key.Key, Lines = g.OrderBy(l => l.Order).ThenBy(l => l.Name).ToList() })
            .OrderBy(g => g.Offer)
            .ThenBy(g => g.Lines.Min(l => l.Order))
            .ThenBy(g => g.Lines[0].Name)
            .ToList();

        var host = groups.FirstOrDefault(g => g.Lines.Any(l => !IsRate(l)));
        if (host != null)
            foreach (var ratesOnly in groups.Where(g => g != host && g.Lines.All(IsRate)).ToList())
            {
                host.Lines.AddRange(ratesOnly.Lines);
                groups.Remove(ratesOnly);
            }

        foreach (var g in groups)
        {
            var invoiced = g.Lines.Where(l => !IsRate(l) && !l.Recurring).ToList();
            if (invoiced.Select(l => l.InvoiceOnCompletion).Distinct().Count() > 1)
                throw new BusinessException(Texts.Format(App.Translations.Integrations.MapInvoiceMixed, string.Join(", ", invoiced.Where(l => l.InvoiceOnCompletion).Select(l => $"'{l.Name}'")), string.Join(", ", invoiced.Where(l => !l.InvoiceOnCompletion).Select(l => $"'{l.Name}'"))));
            g.InvoiceOnCompletion = invoiced.Any(l => l.InvoiceOnCompletion);
        }
        return groups;
    }

    public static string ServiceKey(ErpDealLine line, string currency) =>
        line.PriceItemId != null ? "PI:" + line.PriceItemId : "LINE:" + Slug(line.Name) + ":" + (currency ?? "").Trim().ToUpperInvariant();

    public static ErpServiceData Service(ErpDealLine line, string currency)
    {
        var isCatalogue = line.PriceItemId != null;
        var qualified = IsQualified(line);
        return new ErpServiceData
        {
            Key = ServiceKey(line, currency),
            Code = isCatalogue
                ? ServiceCodePrefix + Truncate(SlugOrItem(ItemPart(line)), MaxItemSlugLength) + "-" + ShortHash(line.PriceItemId)
                : ServiceCode(line.Name) + "-" + (currency ?? "").Trim().ToUpperInvariant(),

            Name = isCatalogue && !qualified ? string.Join(" – ", new[] { line.ProductName, line.TierName, line.Name }.Where(s => !string.IsNullOrWhiteSpace(s))) : Trim(line.Name),
            Description = Trim(line.Description),
            Recurring = line.Recurring,
            Unit = Trim(line.Unit),

            Delivery = DeliveryOf(line) == ErpDelivery.None ? null : DeliveryOf(line),
        };
    }

    public static IReadOnlyList<ErpServiceData> Services(IEnumerable<ErpDealLine> lines, string currency) =>
        (lines ?? Enumerable.Empty<ErpDealLine>())
            .GroupBy(l => ServiceKey(l, currency))
            .Select(g =>
            {
                var service = Service(g.First(), currency);
                service.Unit = g.Select(l => Trim(l.Unit)).FirstOrDefault(u => u.Length > 0) ?? "";
                return service;
            })
            .ToList();

    public static IReadOnlyList<ErpServiceData> HandWrittenServices(IEnumerable<ErpDealLine> lines, string currency) =>
        Services((lines ?? Enumerable.Empty<ErpDealLine>()).Where(l => l.PriceItemId == null), currency);

    public static (Dictionary<string, string> Ids, List<string> Missing) CatalogueServiceIds(IEnumerable<ErpDealLine> lines, string currency, Func<string, string> serviceOf)
    {
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in (lines ?? Enumerable.Empty<ErpDealLine>()).Where(l => l.PriceItemId != null))
        {
            var key = ServiceKey(line, currency);
            if (!seen.Add(key))
                continue;
            var id = Trim(serviceOf(line.PriceItemId));
            if (id.Length > 0)
                ids[key] = id;
            else
                missing.Add(Trim(line.Name));
        }
        return (ids, missing);
    }

    private static bool IsQualified(ErpDealLine line) =>
        !string.IsNullOrWhiteSpace(line.ProductName) && Trim(line.Name).StartsWith(Trim(line.ProductName), StringComparison.OrdinalIgnoreCase);

    private static string ItemPart(ErpDealLine line)
    {
        var name = Trim(line.Name);
        var at = IsQualified(line) ? name.LastIndexOf(" – ", StringComparison.Ordinal) : -1;
        return at < 0 ? name : name.Substring(at + 3);
    }

    public static string ServiceCode(string name) => ServiceCodePrefix + SlugOrItem(name);

    public static string StandardPriceListKey(string currency) => "STANDARD:" + (currency ?? "").Trim().ToUpperInvariant();
    public static string StandardPriceListName(string currency) => "Standard " + (currency ?? "").Trim().ToUpperInvariant();

    public static bool IsCataloguePriceList(string ledgerKey) =>
        ledgerKey != null && (ledgerKey.StartsWith("STANDARD:", StringComparison.Ordinal) || ledgerKey.StartsWith("TIER:", StringComparison.Ordinal)
            || ledgerKey.StartsWith("GLOBAL:", StringComparison.Ordinal));

    public static string CustomerPriceListKey(Company company, string currency) => "CUSTOMER:" + company.Id + ":" + (currency ?? "").Trim().ToUpperInvariant();
    public static string CustomerPriceListName(Company company, string currency) => $"{Trim(company?.Name)} ({(currency ?? "").Trim().ToUpperInvariant()})";

    public static bool IsCustomerPriceList(string ledgerKey) => ledgerKey != null && ledgerKey.StartsWith("CUSTOMER:", StringComparison.Ordinal);

    public static (Guid CompanyId, string Currency)? ParseCustomerPriceListKey(string ledgerKey)
    {
        if (!IsCustomerPriceList(ledgerKey))
            return null;
        var parts = ledgerKey.Split(':');
        return parts.Length >= 3 && Guid.TryParse(parts[1], out var id) ? (id, parts[2].Trim().ToUpperInvariant()) : ((Guid, string)?)null;
    }

    public static List<(ErpDealLine Line, ErpEntitlementData Entitlement)> Entitlements(IEnumerable<ErpDealLine> lines, string currency, DateTime today)
    {
        var result = new List<(ErpDealLine, ErpEntitlementData)>();
        foreach (var line in ExportLines(lines))
        {
            string kind;
            if (IsRate(line))
                kind = ErpEntitlementData.KindRate;
            else if (line.Recurring)
                kind = DeliveryOf(line) == ErpDelivery.Support ? ErpEntitlementData.KindSla : ErpEntitlementData.KindSubscription;
            else
                continue;
            var rate = kind == ErpEntitlementData.KindRate;
            result.Add((line, new ErpEntitlementData
            {
                ExternalId = ErpExternalId.Of(ErpLedger.KindLine, line.LocalId),
                Kind = kind,
                Name = Trim(line.Name),
                Rate = rate ? UnitPrice(line) : PeriodPrice(line),
                Unit = Trim(line.Unit).Length > 0 ? Trim(line.Unit) : rate ? "h" : "",
                Currency = (currency ?? "").Trim().ToUpperInvariant(),
                Quantity = Quantity(line),
                BillingFrequency = rate ? null : FrequencyName(line.BillingMonths),
                ValidFrom = DateOrNull(line.ValidFrom) ?? DateOrNull(line.NextBilling) ?? today.Date,
                Delivery = WireDeliveryOf(line),
            }));
        }
        return result;
    }

    public static string FrequencyName(int months) => months == 3 ? "QUARTERLY" : months == 6 ? "SEMIYEARLY" : months == 12 ? "YEARLY" : "MONTHLY";

    public static IReadOnlyList<ErpDealLine> CustomerPriceRows(IEnumerable<ErpDealLine> dealLines) =>
        (dealLines ?? Enumerable.Empty<ErpDealLine>()).Where(l => !string.IsNullOrWhiteSpace(l.Name) && !l.Optional && UnitPrice(l) > 0).ToList();

    public static List<ErpPriceRow> ExceptionRows(IEnumerable<ErpPriceRow> rows, IReadOnlyDictionary<string, decimal> standard) =>
        (rows ?? Enumerable.Empty<ErpPriceRow>())
            .Where(r => standard == null || !standard.TryGetValue(r.ServiceId, out var price) || price != r.Price)
            .ToList();

    public static string GroupKey(ErpDealLine line) => line.OrderGroup > 0 ? "G" + line.OrderGroup : "L" + line.LocalId;

    public static IReadOnlyList<IReadOnlyList<ErpDealLine>> OrderGroups(IEnumerable<ErpDealLine> orderedLines) =>
        (orderedLines ?? Enumerable.Empty<ErpDealLine>())
            .GroupBy(GroupKey)
            .Select(g => (IReadOnlyList<ErpDealLine>)g.OrderBy(l => l.Order).ThenBy(l => l.Name).ToList())
            .OrderBy(g => g.Min(l => l.Order))
            .ThenBy(g => g[0].Name)
            .ToList();

    public static ErpOrderData Order(Deal deal, IReadOnlyList<ErpDealLine> lines, string currency, DateTime today) =>
        Order(deal?.DealNumber, deal?.Name, deal?.ExpectedClosure, lines, currency, today);

    public static ErpOrderData Order(string dealNumber, string dealName, string expectedClosure, IReadOnlyList<ErpDealLine> lines, string currency, DateTime today)
    {
        var number = Trim(dealNumber);
        if (string.IsNullOrEmpty(number))
            throw new BusinessException(Texts.Format(App.Translations.Integrations.DealHasDealNumberErp, dealName));

        CheckBillingDates(lines, today);

        var starts = lines.Where(l => l.Recurring && l.ValidFrom.HasValue).Select(l => l.ValidFrom.Value.Date).ToList();
        return new ErpOrderData
        {
            GroupKey = GroupKey(lines[0]),
            SaleName = $"{number} {Trim(dealName)}".Trim(),
            Currency = Trim(currency),
            RequiredDate = starts.Count > 0 ? starts.Min() : RequiredDate(expectedClosure, today),
            InvoiceOnCompletion = lines.Any(l => !IsRate(l) && !l.Recurring && l.InvoiceOnCompletion),
            Lines = lines.Select(l => DocumentLine(l, currency)).ToList(),
        };
    }

    public static ErpOrderData Order(Deal deal, ErpDocumentGroup group, string currency, DateTime today)
    {
        var order = Order(deal, group.Lines, currency, today);
        order.GroupKey = group.GroupKey;
        order.InvoiceOnCompletion = group.InvoiceOnCompletion;
        return order;
    }

    public const int OfferValidDays = 30;

    public static ErpOfferData Offer(Deal deal, ErpDocumentGroup group, string currency, DateTime today) =>
        Offer(deal?.DealNumber, deal?.Name, group, currency, today);

    public static ErpOfferData Offer(string dealNumber, string dealName, ErpDocumentGroup group, string currency, DateTime today)
    {
        var number = Trim(dealNumber);
        if (string.IsNullOrEmpty(number))
            throw new BusinessException(Texts.Format(App.Translations.Integrations.DealHasDealNumberErp, dealName));
        CheckBillingDates(group.Lines, today);
        return new ErpOfferData
        {
            GroupKey = group.GroupKey,
            SaleName = $"{number} {Trim(dealName)}".Trim(),
            Currency = Trim(currency),
            ValidUntil = today.Date.AddDays(OfferValidDays),
            InvoiceOnCompletion = group.InvoiceOnCompletion,
            Lines = group.Lines.Select(l => DocumentLine(l, currency)).ToList(),
        };
    }

    private static ErpOrderLine DocumentLine(ErpDealLine l, string currency) => new ErpOrderLine
    {
        LocalId = l.LocalId,
        Name = Trim(l.Name),
        Description = Trim(l.Description),
        Quantity = Quantity(l),
        UnitPrice = PeriodPrice(l),
        ServiceKey = ServiceKey(l, currency),
        Unit = Trim(l.Unit),
        BillingMonths = l.Recurring ? l.BillingMonths : 1,
        ExternalId = ErpExternalId.Of(ErpLedger.KindLine, l.LocalId),
        ValidFrom = l.Recurring ? l.ValidFrom?.Date : null,
        BillingStart = l.Recurring ? l.NextBilling?.Date : null,
        LastDayOfMonth = l.Recurring && l.EndOfMonthBilling ? true : (bool?)null,

        Delivery = WireDeliveryOf(l) ?? ErpDelivery.None,
    };

    public static void CheckBillingDates(IEnumerable<ErpDealLine> lines, DateTime today)
    {
        var late = (lines ?? Enumerable.Empty<ErpDealLine>())
            .Where(l => l.Recurring && l.NextBilling.HasValue && l.NextBilling.Value.Date < today.Date)
            .ToList();
        if (late.Count > 0)
            throw new BusinessException(Texts.Format(App.Translations.Integrations.MapNextBillingPast, string.Join(", ", late.Select(l => $"'{l.Name}' ({l.NextBilling:d.M.yyyy})"))));
    }

    public static DateTime RequiredDate(string expectedClosure, DateTime today)
    {
        var text = Trim(expectedClosure);
        if (!string.IsNullOrEmpty(text)
            && (DateTime.TryParse(text, CultureInfo.GetCultureInfo("cs-CZ"), DateTimeStyles.None, out var parsed)
                || DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed)))
            return parsed.Date;
        return today.Date;
    }

    private static string SlugOrItem(string name)
    {
        var slug = Slug(name);
        return string.IsNullOrEmpty(slug) ? "ITEM" : slug;
    }

    private static string Truncate(string slug, int max) => slug.Length <= max ? slug : slug.Substring(0, max).TrimEnd('-');

    private static string Slug(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";

        var normalized = value.Trim().Normalize(NormalizationForm.FormD);
        var stripped = new StringBuilder(normalized.Length);
        foreach (var c in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;
            stripped.Append(char.ToUpperInvariant(c));
        }

        var slug = new StringBuilder(stripped.Length);
        var pendingSeparator = false;
        foreach (var c in stripped.ToString())
        {
            if (c < 128 && char.IsLetterOrDigit(c))
            {
                if (pendingSeparator && slug.Length > 0)
                    slug.Append('-');
                pendingSeparator = false;
                slug.Append(c);
            }
            else
                pendingSeparator = true;
        }

        if (slug.Length <= MaxSlugLength)
            return slug.ToString();
        return slug.ToString(0, MaxSlugLength - 7).TrimEnd('-') + "-" + ShortHash(stripped.ToString());
    }

    private static string ShortHash(string value)
    {
        var hash = 2166136261u;
        foreach (var c in value ?? "")
        {
            hash ^= c;
            hash *= 16777619u;
        }
        return (hash & 0xFFFFFF).ToString("x6", CultureInfo.InvariantCulture);
    }

    private static string Trim(string value) => string.IsNullOrWhiteSpace(value) ? "" : value.Trim();
}
