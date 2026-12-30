namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

public sealed class ErpCompanyData
{
    public string Name;
    public string Ico;
    public string Vat;
    public string Email;
    public string Phone;
    public string Street;
    public string City;
    public string Zip;

    public string Country;

    public string Language;

    public int? PaymentDueDays;

    public string Fingerprint() => ErpFingerprint.Of(Name, Ico, Vat, Email, Phone, Street, City, Zip, Country, Language, PaymentDueDays?.ToString(CultureInfo.InvariantCulture));
}

public sealed class ErpContactData
{
    public string Name;
    public string Title;
    public string Email;
    public string Phone;

    public string EstablishmentExternalId;

    public List<string> Roles = new List<string>();

    public bool Billing
    {
        get => Roles.Contains(ContactRoles.Billing);
        set => SetRole(ContactRoles.Billing, value);
    }

    public bool Approver
    {
        get => Roles.Contains(ContactRoles.Approver);
        set => SetRole(ContactRoles.Approver, value);
    }

    public bool Has(string role) => Roles.Contains(role);

    private void SetRole(string role, bool on)
    {
        Roles.Remove(role);
        if (on)
            Roles.Add(role);
        Roles = ContactRoles.Normalize(Roles);
    }

    public string Fingerprint()
    {
        var parts = new List<string> { Name, Title, Email, Phone, Billing ? "B" : "", Approver ? "A" : "" };
        var other = string.Join(",", ContactRoles.Normalize(Roles).Where(r => r != ContactRoles.Billing && r != ContactRoles.Approver));
        if (other.Length > 0 || !string.IsNullOrEmpty(EstablishmentExternalId))
            parts.Add(other + (string.IsNullOrEmpty(EstablishmentExternalId) ? "" : "@" + EstablishmentExternalId));
        return ErpFingerprint.Of(parts.ToArray());
    }
}

public sealed class ErpEstablishmentData
{

    public string ExternalId;
    public string Name;
    public string Street;
    public string City;
    public string Zip;
    public string Country;

    public string BillingCompanyExternalId;
    public string Type;
    public bool Active = true;

    public string Fingerprint() => ErpFingerprint.Of(Name, Street, City, Zip, Country, BillingCompanyExternalId, Type, Active ? "A" : "C");
}

public sealed class ErpServiceData
{

    public string Key;

    public string Code;
    public string Name;
    public string Description;

    public bool Recurring;

    public string Unit;

    public string Delivery;

    public string Fingerprint() => ErpFingerprint.Of(Name, Description, Recurring ? "R" : "O", Unit, Delivery ?? "");
}

public sealed class ErpOrderLine
{

    public string LocalId;
    public string Name;
    public string Description;
    public decimal Quantity;
    public decimal UnitPrice;

    public string ServiceKey;

    public string Unit;

    public DateTime? ValidFrom;
    public DateTime? BillingStart;
    public bool? LastDayOfMonth;

    public int BillingMonths = 1;

    public string ExternalId;

    public string Delivery = ErpDelivery.None;
}

public sealed class ErpOrderData
{

    public string GroupKey;

    public string SaleName;

    public string Currency;
    public DateTime RequiredDate;

    public bool InvoiceOnCompletion;
    public List<ErpOrderLine> Lines = new List<ErpOrderLine>();

    public string ExternalId;
    public string SaleExternalId;

    public string DeliveryApp = ErpDelivery.AppNone;
}

public sealed class ErpOfferData
{
    public string GroupKey;
    public string SaleName;
    public string Currency;
    public DateTime ValidUntil;

    public bool InvoiceOnCompletion;
    public List<ErpOrderLine> Lines = new List<ErpOrderLine>();
    public string ExternalId;
    public string SaleExternalId;
    public string DeliveryApp = ErpDelivery.AppNone;
}

public sealed class ErpOfferResult
{
    public string SaleId;
    public string SaleNumber;
    public string OfferId;
    public string OfferNumber;

    public List<string> LineIds = new List<string>();
}

public sealed class ErpOrderResult
{
    public string SaleId;
    public string SaleNumber;
    public string OrderId;
    public string OrderNumber;

    public List<string> LineIds = new List<string>();
}

public sealed class ErpCustomerUpsert
{
    public string ExternalId;
    public ErpCompanyData Data;

    public bool UpdateExisting;
    public string Currency;
    public string PriceListId;
    public List<ErpContactUpsert> Contacts = new List<ErpContactUpsert>();

    public List<ErpEstablishmentData> Establishments = new List<ErpEstablishmentData>();
}

public sealed class ErpContactUpsert
{
    public string ExternalId;

    public string ErpId;
    public ErpContactData Data;
    public bool UpdateExisting;

    public bool SetRoles;
}

public sealed class ErpCustomerResult
{
    public string CompanyId;
    public bool CompanyCreated;
    public string CustomerId;

    public string PriceListId;

    public Dictionary<string, string> ContactIds = new Dictionary<string, string>(StringComparer.Ordinal);

    public List<string> Notes = new List<string>();
}

public sealed class ErpPriceRow
{
    public string ServiceId;
    public string Name;
    public decimal Price;
}

public sealed class ErpPriceListData
{

    public string ExternalId;
    public string Name;

    public string OriginId;

    public bool? IsDefault;

    public string CurrencyCode;
    public List<ErpPriceRow> Rows = new List<ErpPriceRow>();
}

public sealed class ErpChangeRequest
{

    public DateTime? Since;
    public List<string> CompanyIds = new List<string>();
    public List<string> PriceListIds = new List<string>();

    public List<string> SaleIds = new List<string>();
}

public sealed class ErpChangeSet
{
    public DateTime Until;
    public List<ErpCompanyState> Companies = new List<ErpCompanyState>();
    public List<ErpPriceListState> PriceLists = new List<ErpPriceListState>();
    public List<ErpSaleState> Sales = new List<ErpSaleState>();

    public List<ErpInvoiceState> Invoices = new List<ErpInvoiceState>();
}

public sealed class ErpCompanyState
{
    public string Id;
    public ErpCompanyData Data = new ErpCompanyData();
    public string Currency;
    public string PriceListId;
    public List<ErpContactState> Contacts = new List<ErpContactState>();
}

public sealed class ErpContactState
{
    public string Id;

    public string ExternalId;
    public ErpContactData Data = new ErpContactData();
    public bool Active = true;
}

public sealed class ErpPriceListState
{
    public string Id;
    public string Name;
    public string OriginId;
    public List<ErpPriceRow> Rows = new List<ErpPriceRow>();

    public string Snapshot() => ErpPriceSnapshot.Write(Rows.Select(r => (r.ServiceId, r.Price)));
}

public sealed class ErpSaleState
{
    public string Id;

    public string ExternalId;
    public string Number;
    public string Name;
    public string CompanyId;
    public List<ErpOrderState> Orders = new List<ErpOrderState>();
    public List<ErpSubscriptionState> Subscriptions = new List<ErpSubscriptionState>();
    public List<ErpOfferState> Offers = new List<ErpOfferState>();
}

public sealed class ErpOfferState
{
    public string Id;

    public string ExternalId;
    public string Number;
    public string Status;
    public DateTime? ValidUntil;

    public List<string> OrderIds = new List<string>();
}

public sealed class ErpInvoiceState
{
    public string Id;

    public string ExternalId;
    public string Number;

    public string Status;
    public DateTime? DueDate;
    public DateTime? PaidDate;
    public decimal Total;
    public decimal? AmountPaid;

    public string Describe() => $"{(string.IsNullOrEmpty(Number) ? "(draft)" : Number)} {Status}, {Total.ToString("#,##0.##", CultureInfo.InvariantCulture)}"
        + (DueDate.HasValue ? $", due {DueDate:d.M.yyyy}" : "") + (PaidDate.HasValue ? $", paid {PaidDate:d.M.yyyy}" : "");
}

public sealed class ErpOrderState
{
    public string Id;

    public string ExternalId;
    public string Number;
    public string Status;
    public bool InvoiceOnCompletion;

    public ErpInvoiceState Invoice;
    public List<ErpOrderLineState> Lines = new List<ErpOrderLineState>();
}

public sealed class ErpOrderLineState
{
    public string Id;

    public string ExternalId;
    public string ServiceId;
    public string Name;
    public decimal Quantity;
    public decimal UnitPrice;
    public string SubscriptionId;
}

public sealed class ErpSubscriptionState
{
    public string Id;
    public string ServiceId;
    public string Name;
    public decimal Quantity;
    public decimal UnitPrice;
    public DateTime? ValidFrom;
    public DateTime? ValidTo;
    public DateTime? NextBilling;
    public bool LastDayOfMonth;

    public int BillingMonths = 1;
    public List<string> OrderLineIds = new List<string>();

    public bool Active(DateTime today) => !ValidTo.HasValue || ValidTo.Value.Date >= today.Date;

    public string Fingerprint() => ErpFingerprint.Of(
        Quantity.ToString(CultureInfo.InvariantCulture), UnitPrice.ToString(CultureInfo.InvariantCulture), BillingMonths.ToString(CultureInfo.InvariantCulture),
        ValidFrom?.ToString("yyyy-MM-dd"), ValidTo?.ToString("yyyy-MM-dd"), NextBilling?.ToString("yyyy-MM-dd"), LastDayOfMonth ? "L" : "");

    public string Describe() =>
        $"{Quantity.ToString("0.##", CultureInfo.InvariantCulture)} × {UnitPrice.ToString("0.##", CultureInfo.InvariantCulture)}"
        + (BillingMonths == 1 ? " monthly" : BillingMonths == 3 ? " quarterly" : BillingMonths == 6 ? " half-yearly" : BillingMonths == 12 ? " yearly" : $" every {BillingMonths} months")
        + $", from {ValidFrom:d.M.yyyy}" + (ValidTo.HasValue ? $" to {ValidTo:d.M.yyyy}" : ", open-ended")
        + (NextBilling.HasValue ? $", next invoice {NextBilling:d.M.yyyy}" : "")
        + (LastDayOfMonth ? " (end of month)" : "");
}

public static class ErpOrderStatus
{
    public const string Confirmed = "CONFIRMED";
    public const string Cancelled = "CANCELLED";
    public const string Declined = "DECLINED";

    public static bool IsFinal(string status) => status == Cancelled || status == Declined;
}

public static class ErpOfferStatus
{
    public const string New = "NEW";
    public const string Sent = "SENT";
    public const string Confirmed = "CONFIRMED";
    public const string Declined = "DECLINED";
    public const string Expired = "EXPIRED";
    public const string Cancelled = "CANCELLED";

    public static bool IsFinal(string status) => status == Confirmed || status == Declined || status == Cancelled;
}

[Flags]
public enum ErpCapabilities
{
    None = 0,
    CustomersOut = 1 << 0,
    ContactsOut = 1 << 1,
    CatalogueOut = 1 << 2,
    CatalogueIn = 1 << 3,
    PriceListsOut = 1 << 4,
    PriceListsIn = 1 << 5,
    Orders = 1 << 6,
    Offers = 1 << 7,
    Subscriptions = 1 << 8,
    InvoicesOut = 1 << 9,
    RecurringOut = 1 << 10,
    InvoiceStatusIn = 1 << 11,
    EstablishmentsIn = 1 << 12,
    DeliveryNotesIn = 1 << 13,
    ChangesFeed = 1 << 14,
    Push = 1 << 15,
    Applications = 1 << 16,
}

public interface IErpAdapter
{

    string SystemName { get; }
    ErpCapabilities Capabilities { get; }
}

public interface ICustomerSync : IErpAdapter
{

    ErpCustomerResult UpsertCustomer(ErpCustomerUpsert customer);
}

public interface ICatalogueSync : IErpAdapter
{

    Dictionary<string, string> UpsertServices(IReadOnlyList<ErpServiceData> services, bool updateExisting);
}

public interface IPriceListSync : IErpAdapter
{
    string CreatePriceList(ErpPriceListData priceList);

    void MergePriceList(string priceListId, ErpPriceListData priceList);
}

public interface IOrderDocuments : IErpAdapter
{

    ErpOrderResult CreateOrder(string companyId, string saleId, ErpOrderData order, IReadOnlyDictionary<string, string> serviceIdByKey);

    ErpOfferResult CreateOffer(string companyId, string saleId, ErpOfferData offer, IReadOnlyDictionary<string, string> serviceIdByKey);

    void CancelOrder(string orderId, string label);
}

public interface IInvoicing : IErpAdapter
{
    ErpInvoiceResult CreateInvoice(ErpInvoiceRequest invoice);

    List<ErpInvoiceState> ReadInvoices(IReadOnlyList<string> erpIds);
}

public interface IChangesFeed : IErpAdapter
{
    ErpChangeSet ReadChanges(ErpChangeRequest request);
}

public interface IPushReceiver : IErpAdapter
{

    ErpChangeSet ParsePush(string body);
}

public interface IApplications : IErpAdapter
{
    void UpsertApplication(ErpApplicationData application);
    void UpsertEntitlement(ErpEntitlementData entitlement);
}

public interface IProjects : IErpAdapter
{

    string CreateProject(ErpProjectData project);
}

public sealed class ErpProjectData
{

    public List<string> ExternalIds = new List<string>();

    public List<string> ApplicationExternalIds = new List<string>();

    public ErpApplicationData Application;
    public string Name = "";
    public string Description = "";

    public string Kind = "";
    public bool Billable;
    public decimal Hours;
    public string ContactName = "";
    public string ContactEmail = "";

    public string Owner = "";

    public string RequestedBy = "";
    public string DealNumber = "";
}

public sealed class ErpApplicationData
{

    public List<string> ExternalIds = new List<string>();
    public string Name;

    public Guid SaleId;
    public string SaleNumber;
    public ErpCompanyData Company;

    public string CompanyExternalId;
    public List<ErpContactData> Contacts = new List<ErpContactData>();

    public ErpContactData ApprovalContact;
}

public sealed class ErpEntitlementData
{
    public const string KindRate = "RATE";
    public const string KindSubscription = "SUBSCRIPTION";
    public const string KindSla = "SLA";

    public string ExternalId;
    public List<string> ApplicationExternalIds = new List<string>();
    public string Kind;
    public string Name;

    public decimal Rate;
    public string Unit;
    public string Currency;
    public decimal Quantity;

    public string BillingFrequency;
    public DateTime? ValidFrom;
    public DateTime? ValidTo;
    public string Delivery;
    public Guid SaleId;
    public string OrderNumber;

    public string Fingerprint() => ErpFingerprint.Of(Kind, Name, Rate.ToString(CultureInfo.InvariantCulture), Unit, Currency,
        Quantity.ToString(CultureInfo.InvariantCulture), BillingFrequency, ValidFrom?.ToString("yyyy-MM-dd"), ValidTo?.ToString("yyyy-MM-dd"), Delivery);
}

public interface IErpConnector : ICustomerSync, ICatalogueSync, IPriceListSync, IOrderDocuments, IChangesFeed
{
}

public sealed class ErpInvoiceLine
{
    public string Name;
    public string Description;
    public decimal Quantity = 1;
    public decimal UnitPrice;

    public string Unit;

    public decimal? VatRate;
    public string ExternalId;
}

public sealed class ErpInvoiceRequest
{

    public string ExternalId;

    public string CustomerId;
    public string CustomerExternalId;
    public ErpCompanyData Customer;
    public string Currency;
    public DateTime IssueDate;
    public DateTime DueDate;

    public string Description;
    public string Note;

    public decimal VatRate;
    public bool VatApplicable = true;
    public List<ErpInvoiceLine> Lines = new List<ErpInvoiceLine>();
}

public sealed class ErpInvoiceResult
{
    public string Id;
    public string Number;
    public decimal Total;

    public string Status;
}

public static class ErpDelivery
{
    public const string AppNone = "NONE";
    public const string AppMakej = "MAKEJ";

    public const string AppDefault = "DEFAULT";
    public static readonly string[] Apps = { AppNone, AppMakej };

    public const string None = "NONE";
    public const string Project = "PROJECT";
    public const string Support = "SUPPORT";

    public const string Rate = "RATE";
    public static readonly string[] Kinds = { None, Project, Support, Rate };

    public static string NormalizeApp(string value) => Normalize(value, Apps, AppNone);
    public static string NormalizeKind(string value) => Normalize(value, Kinds, None);

    public static bool IsApp(string value) => Array.IndexOf(Apps, (value ?? "").Trim().ToUpperInvariant()) >= 0;
    public static bool IsKind(string value) => Array.IndexOf(Kinds, (value ?? "").Trim().ToUpperInvariant()) >= 0;

    public static string AppOf(DeliveryApp entry)
    {
        var code = (entry?.Code ?? "").Trim().ToUpperInvariant();
        return code.Length > 0 && code != AppDefault && IsApp(code) ? code : "";
    }

    public static string KindOf(DeliveryKind entry)
    {
        var code = (entry?.Code ?? "").Trim().ToUpperInvariant();
        return code.Length > 0 && IsKind(code) ? code : None;
    }

    public static DeliveryApp AppEntry(string code)
    {
        var c = (code ?? "").Trim().ToUpperInvariant();
        return DeliveryApp.AllEntries.ToList().FirstOrDefault(e => e.Code == (c.Length == 0 ? AppDefault : c))
            ?? throw new BusinessException(Texts.Format(App.Translations.Integrations.ModelUnknownApp, code, AppDefault + ", " + string.Join(", ", Apps)));
    }

    public static DeliveryKind KindEntry(string code)
    {
        var c = (code ?? "").Trim().ToUpperInvariant();
        return DeliveryKind.AllEntries.ToList().FirstOrDefault(e => e.Code == (c.Length == 0 ? None : c))
            ?? throw new BusinessException(Texts.Format(App.Translations.Integrations.ModelUnknownKind, code, string.Join(", ", Kinds)));
    }

    private static string Normalize(string value, string[] known, string fallback)
    {
        var v = (value ?? "").Trim().ToUpperInvariant();
        if (v.Length == 0)
            return fallback;
        if (Array.IndexOf(known, v) < 0)
            throw new BusinessException(Texts.Format(App.Translations.Integrations.ModelNotOneOf, value, string.Join(", ", known)));
        return v;
    }
}

public static class ErpPeriod
{
    public static string Suffix(DateTime start, int months)
    {
        var first = new DateTime(start.Year, start.Month, 1);
        if (months <= 1)
            return first.ToString("yyyy/MM", CultureInfo.InvariantCulture);
        var last = first.AddMonths(months - 1);
        return first.ToString("yyyy/MM", CultureInfo.InvariantCulture) + "–" + last.ToString("yyyy/MM", CultureInfo.InvariantCulture);
    }

    public static DateTime Next(DateTime start, int months) => start.Date.AddMonths(months <= 1 ? 1 : months);
}

public sealed class ErpRetryableException : Exception
{
    public ErpRetryableException(string message, Exception inner = null) : base(message, inner) { }
}

public static class ErpExternalId
{
    public const string Prefix = "closeveo:";
    public static string Of(string kind, string localId) => Prefix + (kind ?? "").ToLowerInvariant() + ":" + localId;

    public static string LocalIdOf(string kind, string externalId)
    {
        var prefix = Of(kind, "");
        return externalId != null && externalId.StartsWith(prefix, StringComparison.Ordinal) && externalId.Length > prefix.Length
            ? externalId.Substring(prefix.Length)
            : null;
    }
}

public static class ErpFingerprint
{
    public static string Of(params string[] parts)
    {
        var hash = 14695981039346656037UL;
        foreach (var part in parts)
        {
            foreach (var c in (part ?? "").Trim())
            {
                hash ^= c;
                hash *= 1099511628211UL;
            }
            hash ^= 0x1F;
            hash *= 1099511628211UL;
        }
        return hash.ToString("x16", CultureInfo.InvariantCulture);
    }
}

public static class ErpPriceSnapshot
{
    public static string Write(IEnumerable<(string ServiceId, decimal Price)> rows) =>
        string.Join(";", (rows ?? Enumerable.Empty<(string, decimal)>())
            .Where(r => !string.IsNullOrEmpty(r.ServiceId))
            .OrderBy(r => r.ServiceId, StringComparer.Ordinal)
            .Select(r => r.ServiceId + "=" + r.Price.ToString(CultureInfo.InvariantCulture)));

    public static Dictionary<string, decimal> Read(string snapshot)
    {
        var result = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var part in (snapshot ?? "").Split(';'))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0)
                continue;
            if (decimal.TryParse(part.Substring(eq + 1), NumberStyles.Number, CultureInfo.InvariantCulture, out var price))
                result[part.Substring(0, eq)] = price;
        }
        return result;
    }
}
