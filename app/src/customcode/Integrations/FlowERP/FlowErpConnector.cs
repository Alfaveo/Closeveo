#if PARTNER_CLIENTS
namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Alfaveo.FlowErp.Client;
using Alfaveo.FlowErp.Client.Models.Enums;
using Alfaveo.FlowErp.Client.Models.SaleDocuments;
using ErpCompany = Alfaveo.FlowErp.Client.Models.Common.Company;
using ErpPriceList = Alfaveo.FlowErp.Client.Models.PriceLists.CustomerServicePriceList;
using ErpPriceListItem = Alfaveo.FlowErp.Client.Models.PriceLists.CustomerServicePriceListItem;
using ErpCustomerUpsertDto = Alfaveo.FlowErp.Client.Models.Customers.CustomerUpsert;
using ErpCompanyDataDto = Alfaveo.FlowErp.Client.Models.Customers.CompanyData;
using ErpContactDataDto = Alfaveo.FlowErp.Client.Models.Customers.ContactData;
using ErpContactResultDto = Alfaveo.FlowErp.Client.Models.Customers.ContactResult;
using ErpContactRolesDto = Alfaveo.FlowErp.Client.Models.Customers.ContactRoles;
using ErpServiceUpsertDto = Alfaveo.FlowErp.Client.Models.Catalogue.ServiceUpsert;
using ErpServiceUpsertItemDto = Alfaveo.FlowErp.Client.Models.Catalogue.ServiceUpsertItem;
using ErpServiceUpsertResultDto = Alfaveo.FlowErp.Client.Models.Catalogue.ServiceUpsertResult;
using ErpChanges = Alfaveo.FlowErp.Client.Models.Sync;
using OrderStatus = Alfaveo.FlowErp.Client.Models.Enums.DocumentStatuses.SalesOrderStatus;
using OfferStatus = Alfaveo.FlowErp.Client.Models.Enums.DocumentStatuses.SalesOfferStatus;

public sealed class ErpApiCall
{
    public string Operation;
    public string Target;
    public string Request;
    public string Response;
    public string Error;
    public string ErpId;
    public long DurationMs;
}

public sealed class FlowErpConnector : IErpConnector, IPushReceiver
{

    public const string SystemId = "FlowERP";

    public const ErpCapabilities Can = ErpCapabilities.CustomersOut | ErpCapabilities.ContactsOut | ErpCapabilities.CatalogueOut
        | ErpCapabilities.PriceListsOut | ErpCapabilities.PriceListsIn | ErpCapabilities.Orders | ErpCapabilities.Offers
        | ErpCapabilities.Subscriptions | ErpCapabilities.ChangesFeed | ErpCapabilities.Push | ErpCapabilities.InvoiceStatusIn;
    private const string NotACustomer = "not registered as a customer";

    private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { WriteIndented = false };

    private readonly IFlowErpClient client;
    private readonly string unitText;
    private readonly Action<ErpApiCall> log;
    private readonly ErpTargetSpec target;
    private readonly Dictionary<string, string> unitNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public FlowErpConnector(IFlowErpClient client, string defaultUnitOfMeasure, Action<ErpApiCall> log = null)
        : this(client, new ErpTargetSpec { Code = SystemId, Name = SystemId, Adapter = ErpTargets.AdapterFlowErp, DefaultUnitOfMeasure = defaultUnitOfMeasure, Url = FlowErpApiClient.ResolvedBaseUrl }, log)
    {
    }

    public FlowErpConnector(IFlowErpClient client, ErpTargetSpec target, Action<ErpApiCall> log = null)
    {
        this.client = client ?? throw new ArgumentNullException(nameof(client));
        this.target = target ?? throw new ArgumentNullException(nameof(target));
        unitText = string.IsNullOrWhiteSpace(target.DefaultUnitOfMeasure) ? "Piece" : target.DefaultUnitOfMeasure.Trim();
        this.log = log;
    }

    public string SystemName => target.Code;
    public ErpCapabilities Capabilities => Can;
    private string Address => string.IsNullOrWhiteSpace(target.Url) ? FlowErpApiClient.ResolvedBaseUrl : target.Url;

    public ErpCustomerResult UpsertCustomer(ErpCustomerUpsert data)
    {
        var d = data.Data;
        var body = new ErpCustomerUpsertDto
        {
            ExternalId = data.ExternalId,
            Data = d == null ? null : new ErpCompanyDataDto
            {
                Name = d.Name,
                IdentificationNumber = Empty(d.Ico),
                VatIdentificationNumber = Empty(d.Vat),
                Email = Empty(d.Email),
                Phone = Empty(d.Phone),
                BillingStreet = Empty(d.Street),
                BillingCity = Empty(d.City),
                BillingPostalCode = Empty(d.Zip),
            },
            UpdateExisting = data.UpdateExisting,
            Currency = string.IsNullOrWhiteSpace(data.Currency) ? null : CurrencyCode(data.Currency),
            Country = Empty(d?.Country),
            Language = Empty(d?.Language),
            PaymentDueDays = d?.PaymentDueDays,
            ServicePriceListId = string.IsNullOrWhiteSpace(data.PriceListId) ? (Guid?)null : Guid.Parse(data.PriceListId),
            Contacts = data.Contacts.Select(c => new ErpContactRolesDto
            {
                Id = string.IsNullOrWhiteSpace(c.ErpId) ? (Guid?)null : Guid.Parse(c.ErpId),
                ExternalId = c.ExternalId,
                Data = c.Data == null ? null : new ErpContactDataDto { Name = c.Data.Name, Title = Empty(c.Data.Title), Email = Empty(c.Data.Email), Phone = Empty(c.Data.Phone) },
                UpdateExisting = c.UpdateExisting,
                ReceivesCommunicationFor = c.SetRoles ? ContactRoles.FlowErpDocuments(c.Data?.Roles) : null,

                Roles = c.SetRoles ? ContactRoles.Normalize(c.Data?.Roles) : null,
            }).ToList(),
        };

        var response = Call("customer.upsert", d?.Name ?? data.ExternalId, body, () => client.Customers.UpsertAsync(body));
        var state = response?.Result ?? throw new BusinessException(Texts.Format(App.Translations.Integrations.FlowerpAnsweredCustomerUpsertWithout, d?.Name));
        var result = new ErpCustomerResult
        {
            CompanyId = state.CompanyId.ToString(),
            CompanyCreated = state.CompanyCreated,
            CustomerId = state.CustomerId.ToString(),
            PriceListId = state.ServicePriceListId?.ToString(),
        };
        foreach (var contact in state.Contacts ?? new List<ErpContactResultDto>())
            if (!string.IsNullOrEmpty(contact.ExternalId))
                result.ContactIds[contact.ExternalId] = contact.Id.ToString();

        if (data.Establishments.Count > 0)
            result.Notes.Add($"{Plural(data.Establishments.Count, "establishment")} not sent - the FlowERP customer API has no establishments yet");
        return result;
    }

    private static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    public Dictionary<string, string> UpsertServices(IReadOnlyList<ErpServiceData> services, bool updateExisting)
    {
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        if (services == null || services.Count == 0)
            return ids;

        var body = new ErpServiceUpsertDto
        {
            UpdateExisting = updateExisting,
            Services = services.Select(sv => new ErpServiceUpsertItemDto
            {
                ExternalId = ErpExternalId.Of(ErpLedger.KindService, sv.Key),
                Code = sv.Code,
                Name = sv.Name,
                Description = Empty(sv.Description),
                Type = sv.Recurring ? ServiceType.SUBSCRIPTION : ServiceType.SERVICE,

                BillingFrequency = sv.Recurring ? BillingFrequency.MONTHLY : BillingFrequency.UNKNOWN,

                TaxType = null,
                UnitOfMeasure = UnitName(sv.Unit),

                Delivery = sv.Delivery,
            }).ToList(),
        };

        var response = Call("service.upsert", $"{services.Count} service(s)", body, () => client.Catalogue.UpsertServicesAsync(body));
        var byExternalId = (response?.Result ?? new List<ErpServiceUpsertResultDto>()).ToDictionary(r => r.ExternalId ?? "", r => r.Id.ToString(), StringComparer.Ordinal);
        foreach (var sv in services)
        {
            if (!byExternalId.TryGetValue(ErpExternalId.Of(ErpLedger.KindService, sv.Key), out var id))
                throw new BusinessException(Texts.Format(App.Translations.Integrations.FlowerpAcceptedServiceButReturned, sv.Code));
            ids[sv.Key] = id;
        }
        return ids;
    }

    public string CreatePriceList(ErpPriceListData data)
    {
        var body = ToPriceList(data);
        var response = Call("pricelist.create", data.Name, body, () => client.PriceLists.CreateCustomerServicePriceListAsync(body));
        return IdOrFail(response?.Result?.Id, $"price list '{data.Name}'");
    }

    public void MergePriceList(string priceListId, ErpPriceListData data)
    {
        var body = ToPriceList(data);
        body.Id = Guid.Parse(priceListId);
        body.Merge = true;
        Call("pricelist.merge", data.Name, body, () => client.PriceLists.UpdateCustomerServicePriceListAsync(body), priceListId);
    }

    private static ErpPriceList ToPriceList(ErpPriceListData d) => new ErpPriceList
    {
        ExternalId = d.ExternalId,
        Name = d.Name,
        OriginPriceListId = string.IsNullOrWhiteSpace(d.OriginId) ? (Guid?)null : Guid.Parse(d.OriginId),
        IsDefault = d.IsDefault,
        CurrencyCode = string.IsNullOrWhiteSpace(d.CurrencyCode) ? null : d.CurrencyCode.Trim().ToUpperInvariant(),
        Items = d.Rows.Select(r => new ErpPriceListItem { ServiceId = Guid.Parse(r.ServiceId), Name = Empty(r.Name), Price = r.Price }).ToList(),
    };

    public ErpOrderResult CreateOrder(string companyId, string saleId, ErpOrderData order, IReadOnlyDictionary<string, string> serviceIdByKey)
    {
        var body = new SaleOrder
        {
            ExternalId = order.ExternalId,
            Status = OrderStatus.CONFIRMED,
            RequiredDate = order.RequiredDate,
            InvoiceOnCompletion = order.InvoiceOnCompletion,
            DeliveryApp = DeliveryApp(order.DeliveryApp),

            Sale = new Sale
            {
                Id = string.IsNullOrWhiteSpace(saleId) ? (Guid?)null : Guid.Parse(saleId),
                ExternalId = order.SaleExternalId,
                Name = order.SaleName,
                Company = new ErpCompany { Id = Guid.Parse(companyId) },
                Currency = CurrencyCode(order.Currency),
            },
            Items = order.Lines.Select(l => new SaleOrderItem
            {
                Name = l.Name,
                Description = Empty(l.Description),
                Quantity = l.Quantity,
                UnitPrice = l.UnitPrice,
                UnitOfMeasure = UnitName(l.Unit),
                ServiceId = ServiceId(l, serviceIdByKey),
                ValidFrom = l.ValidFrom,
                BillingStart = l.BillingStart,
                LastDayOfMonth = l.LastDayOfMonth,
                BillingFrequency = FrequencyOf(l.BillingMonths),
                ExternalId = l.ExternalId,
                Delivery = Delivery(l.Delivery),
            }).ToList(),
        };

        var response = Call("order.create", order.SaleName, body, () => client.Sales.CreateOrderAsync(body));
        var sale = response?.Result;
        var created = sale?.Orders?.FirstOrDefault();
        if (sale?.Id == null || created?.Id == null)
            throw new BusinessException(Texts.Format(App.Translations.Integrations.FlowerpCreatedOrderButReturned, order.SaleName));

        return new ErpOrderResult
        {
            SaleId = sale.Id.Value.ToString(),
            SaleNumber = sale.Number ?? "",
            OrderId = created.Id.Value.ToString(),
            OrderNumber = created.Number ?? "",
            LineIds = (created.Items ?? new List<SaleOrderItem>()).Select(i => i.Id?.ToString() ?? "").ToList(),
        };
    }

    public ErpOfferResult CreateOffer(string companyId, string saleId, ErpOfferData offer, IReadOnlyDictionary<string, string> serviceIdByKey)
    {
        var body = new SaleOffer
        {
            ExternalId = offer.ExternalId,
            Status = OfferStatus.NEW,
            ValidUntil = offer.ValidUntil,
            InvoiceOnCompletion = offer.InvoiceOnCompletion,
            DeliveryApp = DeliveryApp(offer.DeliveryApp),
            Sale = new Sale
            {
                Id = string.IsNullOrWhiteSpace(saleId) ? (Guid?)null : Guid.Parse(saleId),
                ExternalId = offer.SaleExternalId,
                Name = offer.SaleName,
                Company = new ErpCompany { Id = Guid.Parse(companyId) },
                Currency = CurrencyCode(offer.Currency),
            },
            Items = offer.Lines.Select(l => new SaleOfferItem
            {
                Name = l.Name,
                Description = Empty(l.Description),
                Quantity = l.Quantity,
                UnitPrice = l.UnitPrice,
                UnitOfMeasure = UnitName(l.Unit),
                ServiceId = ServiceId(l, serviceIdByKey),
                ExternalId = l.ExternalId,
                Delivery = Delivery(l.Delivery),
            }).ToList(),
        };

        var response = Call("offer.create", offer.SaleName, body, () => client.Sales.CreateOfferAsync(body));
        var sale = response?.Result;
        var created = sale?.Offers?.FirstOrDefault();
        if (sale?.Id == null || created?.Id == null)
            throw new BusinessException(Texts.Format(App.Translations.Integrations.FlowerpCreatedOfferButReturned, offer.SaleName));

        return new ErpOfferResult
        {
            SaleId = sale.Id.Value.ToString(),
            SaleNumber = sale.Number ?? "",
            OfferId = created.Id.Value.ToString(),
            OfferNumber = created.Number ?? "",
            LineIds = (created.Items ?? new List<SaleOfferItem>()).Select(i => i.Id?.ToString() ?? "").ToList(),
        };
    }

    private static string DeliveryApp(string value) => string.IsNullOrWhiteSpace(value) || value == ErpDelivery.AppNone ? null : value;
    private static string Delivery(string value) => string.IsNullOrWhiteSpace(value) || value == ErpDelivery.None ? null : value;

    private static Guid? ServiceId(ErpOrderLine line, IReadOnlyDictionary<string, string> serviceIdByKey) =>
        line.ServiceKey != null && serviceIdByKey != null && serviceIdByKey.TryGetValue(line.ServiceKey, out var id) ? Guid.Parse(id) : (Guid?)null;

    public void CancelOrder(string orderId, string label)
    {
        var body = new SaleOrder { Id = Guid.Parse(orderId), Status = OrderStatus.CANCELLED };
        Call("order.cancel", label, body, () => client.Sales.UpdateOrderStatusAsync(body), orderId);
    }

    public ErpChangeSet ReadChanges(ErpChangeRequest request)
    {
        var body = new ErpChanges.ChangeRequest
        {
            Since = request.Since,
            CompanyIds = request.CompanyIds.Select(Guid.Parse).ToList(),
            PriceListIds = request.PriceListIds.Select(Guid.Parse).ToList(),
            SaleIds = request.SaleIds.Select(Guid.Parse).ToList(),
        };

        var response = Call("changes.read", $"{request.CompanyIds.Count} companies, {request.SaleIds.Count} sales", body, () => client.Changes.ReadAsync(body));
        var set = response?.Result ?? throw new BusinessException(App.Translations.Integrations.FlowerpAnsweredChangeRequestWithout);
        return ToChangeSet(set);
    }

    public ErpChangeSet ParsePush(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;
        var pushed = JsonSerializer.Deserialize<ErpChanges.ChangeSet>(body);
        return pushed == null ? null : ToChangeSet(pushed);
    }

    public static ErpChangeSet ToChangeSet(ErpChanges.ChangeSet set) => new ErpChangeSet
    {
        Until = set.Until,
        Companies = (set.Companies ?? new List<ErpChanges.CompanyState>()).Select(c => new ErpCompanyState
        {
            Id = c.Id.ToString(),
            Data = new ErpCompanyData
            {
                Name = c.Name,
                Ico = c.IdentificationNumber,
                Vat = c.VatIdentificationNumber,
                Email = c.Email,
                Phone = c.Phone,
                Street = c.BillingStreet,
                City = c.BillingCity,
                Zip = c.BillingPostalCode,
                Country = c.Country,
                Language = c.Language,
                PaymentDueDays = c.PaymentDueDays,
            },
            Currency = c.Currency,
            PriceListId = c.ServicePriceListId?.ToString(),
            Contacts = (c.Contacts ?? new List<ErpChanges.ContactState>()).Select(x =>
            {
                var codes = x.ReceivesCommunicationFor ?? new List<string>();
                return new ErpContactState
                {
                    Id = x.Id.ToString(),
                    ExternalId = x.ExternalId,
                    Active = !string.Equals(x.Status, "DISABLED", StringComparison.OrdinalIgnoreCase),
                    Data = new ErpContactData
                    {
                        Name = x.Name,
                        Title = x.Title,
                        Email = x.Email,
                        Phone = x.Phone,

                        Roles = ContactRoles.FromFlowErpDocuments(codes),
                    },
                };
            }).ToList(),
        }).ToList(),
        PriceLists = (set.PriceLists ?? new List<ErpChanges.PriceListState>()).Select(l => new ErpPriceListState
        {
            Id = l.Id.ToString(),
            Name = l.Name,
            OriginId = l.OriginPriceListId?.ToString(),
            Rows = (l.Items ?? new List<ErpChanges.PriceListRowState>()).Select(r => new ErpPriceRow { ServiceId = r.ServiceId.ToString(), Name = r.Name, Price = r.Price }).ToList(),
        }).ToList(),
        Sales = (set.Sales ?? new List<ErpChanges.SaleState>()).Select(s => new ErpSaleState
        {
            Id = s.Id.ToString(),
            ExternalId = s.ExternalId,
            Number = s.Number,
            Name = s.Name,
            CompanyId = s.CompanyId?.ToString(),
            Orders = (s.Orders ?? new List<ErpChanges.OrderState>()).Select(o => new ErpOrderState
            {
                Id = o.Id.ToString(),
                ExternalId = o.ExternalId,
                Number = o.Number,
                Status = o.Status,
                InvoiceOnCompletion = o.InvoiceOnCompletion,
                Invoice = o.Invoice == null ? null : new ErpInvoiceState
                {
                    Id = o.Invoice.Id.ToString(),
                    Number = o.Invoice.Number,
                    Status = o.Invoice.Status,
                    DueDate = o.Invoice.DueDate,
                    Total = o.Invoice.Total,
                },
                Lines = (o.Items ?? new List<ErpChanges.OrderLineState>()).Select(i => new ErpOrderLineState
                {
                    Id = i.Id.ToString(),
                    ExternalId = i.ExternalId,
                    ServiceId = i.ServiceId?.ToString(),
                    Name = i.Name,
                    Quantity = i.Quantity,
                    UnitPrice = i.UnitPrice,
                    SubscriptionId = i.SubscriptionId?.ToString(),
                }).ToList(),
            }).ToList(),
            Subscriptions = (s.Subscriptions ?? new List<ErpChanges.SubscriptionState>()).Select(x => new ErpSubscriptionState
            {
                Id = x.Id.ToString(),
                ServiceId = x.ServiceId?.ToString(),
                Name = x.Name,
                Quantity = x.Quantity,
                UnitPrice = x.UnitPrice,
                ValidFrom = x.ValidFrom,
                ValidTo = x.ValidTo,
                NextBilling = x.NextBilling,
                LastDayOfMonth = x.LastDayOfMonth,
                BillingMonths = MonthsOf(x.BillingFrequency),
                OrderLineIds = (x.OrderItemIds ?? new List<Guid>()).Select(g => g.ToString()).ToList(),
            }).ToList(),
            Offers = (s.Offers ?? new List<ErpChanges.OfferState>()).Select(x => new ErpOfferState
            {
                Id = x.Id.ToString(),
                ExternalId = x.ExternalId,
                Number = x.Number,
                Status = x.Status,
                ValidUntil = x.ValidUntil,
                OrderIds = (x.OrderIds ?? new List<Guid>()).Select(g => g.ToString()).ToList(),
            }).ToList(),
        }).ToList(),
    };

    public static BillingFrequency? FrequencyOf(int months) => months switch
    {
        3 => BillingFrequency.QUARTERLY,
        6 => BillingFrequency.SEMIYEARLY,
        12 => BillingFrequency.YEARLY,
        _ => (BillingFrequency?)null,
    };

    public static int MonthsOf(string frequencyCode) => frequencyCode switch
    {
        "QUARTERLY" => 3,
        "SEMIYEARLY" => 6,
        "YEARLY" => 12,
        _ => 1,
    };

    private string UnitName(string lineUnit = null)
    {
        var text = string.IsNullOrWhiteSpace(lineUnit) ? unitText : lineUnit.Trim();
        if (unitNames.TryGetValue(text, out var known))
            return known;
        var unit = Lookup("unit.match", text, () => client.UnitsOfMeasure.MatchAsync(text));
        if (unit == null || string.IsNullOrWhiteSpace(unit.Name))
            throw new BusinessException(string.IsNullOrWhiteSpace(lineUnit)
                ? $"FlowERP does not know the unit '{unitText}' - set Feature FlowErpAPI → DefaultUnitOfMeasure to a unit FlowERP has (e.g. Piece)."
                : $"FlowERP does not know the unit '{text}' of a price line - use a unit FlowERP has (name or symbol), or leave it empty for the default.");
        return unitNames[text] = unit.Name;
    }

    private string CurrencyCode(string currency)
    {
        var match = Lookup("currency.match", currency, () => client.Currencies.MatchAsync(currency ?? ""));
        if (match == null || string.IsNullOrWhiteSpace(match.Code))
            throw new BusinessException(Texts.Format(App.Translations.Integrations.FlowerpDoesKnowCurrencyAdd, currency));
        return match.Code;
    }

    private T Lookup<T>(string operation, string what, Func<Task<T>> send)
    {
        try
        {
            return Wait(send());
        }
        catch (FlowErpApiException ex) when (IsTransportFailure(ex))
        {
            throw new ErpRetryableException($"FlowERP at {Address} did not answer {operation} ({what}): {ex.InnerException?.Message ?? ex.Message}", ex);
        }
        catch (FlowErpApiException ex)
        {
            if (ex.StatusCode == HttpStatusCode.Unauthorized || ex.StatusCode == HttpStatusCode.Forbidden)
                throw new BusinessException(this.target.IsDefault
                    ? $"FlowERP refused the API key (Feature FlowErpAPI → {FlowErpApiClient.ApiKeyVariable})."
                    : $"FlowERP refused the API key of ERP target {this.target.Code}.");
            throw new BusinessException(Texts.Format(App.Translations.Integrations.FlowerpRefused, operation, what, ex.Message));
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException || ex is TaskCanceledException || ex.InnerException is System.Net.Http.HttpRequestException)
        {
            throw new ErpRetryableException($"FlowERP at {Address} did not answer {operation} ({what}): {ex.Message}", ex);
        }
    }

    private T Call<T>(string operation, string target, object request, Func<Task<T>> send, string addressedId = null)
    {
        var entry = new ErpApiCall { Operation = operation, Target = target, Request = Serialize(request), ErpId = addressedId };
        var watch = Stopwatch.StartNew();
        try
        {
            var result = Wait(send());
            entry.Response = Serialize(result);
            if (result is Alfaveo.FlowErp.Client.Responses.CreateResponse created && created.ItemId != Guid.Empty)
                entry.ErpId = created.ItemId.ToString();
            if (result is Alfaveo.FlowErp.Client.Responses.FlowErpResponse plain && !plain.Success)
                throw new BusinessException(Texts.Format(App.Translations.Integrations.FlowerpRefused2, operation, target, plain.Message));
            return result;
        }
        catch (FlowErpApiException ex) when (IsTransportFailure(ex))
        {
            entry.Error = $"retry: {ex.Message}";
            throw new ErpRetryableException($"FlowERP at {Address} did not answer {operation} ({target}): {ex.InnerException?.Message ?? ex.Message}", ex);
        }
        catch (FlowErpApiException ex)
        {
            entry.Response = ex.ResponseBody;
            var message = ex.Message ?? "";
            if (message.IndexOf(NotACustomer, StringComparison.OrdinalIgnoreCase) >= 0
                || (ex.ResponseBody ?? "").IndexOf(NotACustomer, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                entry.Error = "retry: " + message;
                throw new ErpRetryableException($"FlowERP is still registering the company as a customer ({target}).", ex);
            }
            entry.Error = message;
            if (ex.StatusCode == HttpStatusCode.Unauthorized || ex.StatusCode == HttpStatusCode.Forbidden)
                throw new BusinessException(this.target.IsDefault
                    ? $"FlowERP refused the API key (Feature FlowErpAPI → {FlowErpApiClient.ApiKeyVariable})."
                    : $"FlowERP refused the API key of ERP target {this.target.Code}.");
            if (ex.StatusCode == HttpStatusCode.NotFound)
                throw new BusinessException(Texts.Format(App.Translations.Integrations.FlowerpHasEndpointNeedsCrm, operation));
            throw new BusinessException(Texts.Format(App.Translations.Integrations.FlowerpRefused3, operation, target, message));
        }
        catch (BusinessException ex)
        {
            entry.Error ??= ex.Message;
            throw;
        }
        catch (ErpRetryableException)
        {
            throw;
        }
        catch (Exception ex)
        {
            entry.Error = $"{ex.GetType().Name}: {ex.Message}";

            if (ex is System.Net.Http.HttpRequestException || ex is TaskCanceledException || ex.InnerException is System.Net.Http.HttpRequestException)
                throw new ErpRetryableException($"FlowERP at {Address} did not answer {operation} ({target}): {ex.Message}", ex);
            throw new BusinessException(Texts.Format(App.Translations.Integrations.FlowerpCallFailed, operation, target, Address, ex.Message));
        }
        finally
        {
            entry.DurationMs = watch.ElapsedMilliseconds;
            try { log?.Invoke(entry); } catch {   }
        }
    }

    private static bool IsTransportFailure(FlowErpApiException ex) =>
        ex.InnerException is System.Net.Http.HttpRequestException || ex.InnerException is TaskCanceledException
        || ex.StatusCode == HttpStatusCode.BadGateway || ex.StatusCode == HttpStatusCode.ServiceUnavailable || ex.StatusCode == HttpStatusCode.GatewayTimeout;

    private static T Wait<T>(Task<T> task)
    {
        try { return task.GetAwaiter().GetResult(); }
        catch (AggregateException ex) when (ex.InnerException != null) { throw ex.InnerException; }
    }

    private static string IdOrFail(Guid? id, string what)
    {
        if (id == null || id == Guid.Empty)
            throw new BusinessException(Texts.Format(App.Translations.Integrations.FlowerpAcceptedButReturnedId, what));
        return id.Value.ToString();
    }

    private static string Empty(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Serialize(object value)
    {
        try { return value == null ? "" : JsonSerializer.Serialize(value, value.GetType(), Json); }
        catch (Exception ex) { return $"(not serializable: {ex.Message})"; }
    }
}
#else
namespace Closeveo;
public sealed class ErpApiCall
{
    public string Operation;
    public string Target;
    public string Request;
    public string Response;
    public string Error;
    public string ErpId;
    public long DurationMs;
}
#endif
