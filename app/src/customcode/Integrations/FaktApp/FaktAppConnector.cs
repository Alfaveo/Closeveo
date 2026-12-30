#if PARTNER_CLIENTS
namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Alfaveo.FaktApp.Client.Client.Abstractions;
using Alfaveo.FaktApp.Client.Client.Http;
using Alfaveo.FaktApp.Client.Documents;
using Alfaveo.FaktApp.Client.Enum;
using FaktContact = Alfaveo.FaktApp.Client.Shared.Contact;
using FaktCurrency = Alfaveo.FaktApp.Client.Enum.Currency;

public sealed class FaktAppConnector : IErpAdapter, ICustomerSync, IInvoicing, IPushReceiver
{
    public const ErpCapabilities Can = ErpCapabilities.CustomersOut | ErpCapabilities.InvoicesOut | ErpCapabilities.RecurringOut
        | ErpCapabilities.InvoiceStatusIn | ErpCapabilities.Push;

    private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { WriteIndented = false, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private readonly IFaktAppClient client;
    private readonly ErpTargetSpec target;
    private readonly Action<ErpApiCall> log;

    public FaktAppConnector(IFaktAppClient client, ErpTargetSpec target, Action<ErpApiCall> log = null)
    {
        this.client = client ?? throw new ArgumentNullException(nameof(client));
        this.target = target ?? throw new ArgumentNullException(nameof(target));
        this.log = log;
    }

    public string SystemName => target.Code;
    public ErpCapabilities Capabilities => Can;

    public ErpCustomerResult UpsertCustomer(ErpCustomerUpsert data)
    {
        var body = ToContact(data);
        var response = Call("contact.upsert", body.Name ?? data.ExternalId, body, () => client.Contacts.CreateOrUpdateAsync(body));
        var item = response?.Item ?? throw new BusinessException(Texts.Format(App.Translations.Integrations.FaktappAnsweredPartnerUpsertWithout, body.Name));
        return new ErpCustomerResult
        {
            CompanyId = item.Id ?? "",
            CompanyCreated = true,
            CustomerId = item.Id ?? "",
        };
    }

    public static FaktContact ToContact(ErpCustomerUpsert data)
    {
        var d = data?.Data ?? new ErpCompanyData();
        var billing = ContactRoles.InvoiceRecipient(data?.Contacts?.Select(c => c.Data), c => c.Roles);
        return new FaktContact
        {
            ExternalId = data?.ExternalId,
            Name = d.Name,
            IdentificationNumber = Empty(d.Ico),
            VATIdentificationNumber = Empty(d.Vat),
            Email = Empty(billing?.Email) ?? Empty(d.Email),
            Phone = Empty(billing?.Phone) ?? Empty(d.Phone),
            Street = Empty(d.Street),
            City = Empty(d.City),
            PostalCode = Empty(d.Zip),
            Country = CountryOf(d.Country),
            PayVAT = !string.IsNullOrWhiteSpace(d.Vat),
            LegalOrNaturalPerson = string.IsNullOrWhiteSpace(d.Ico) ? (LegalOrNaturalPerson?)null : LegalOrNaturalPerson.Legal,
        };
    }

    public ErpInvoiceResult CreateInvoice(ErpInvoiceRequest request)
    {
        var body = ToInvoice(request, target);
        var response = Call("invoice.create", request.Description ?? request.ExternalId, body, () => client.OutgoingInvoices.CreateAsync(body));
        var item = response?.Item ?? throw new BusinessException(Texts.Format(App.Translations.Integrations.FaktappAnsweredInvoiceCreateWithout, request.ExternalId));
        var state = ToState(item);
        return new ErpInvoiceResult { Id = state.Id, Number = state.Number, Total = state.Total, Status = state.Status };
    }

    public List<ErpInvoiceState> ReadInvoices(IReadOnlyList<string> erpIds)
    {
        var result = new List<ErpInvoiceState>();
        foreach (var id in erpIds ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(id))
                continue;
            var response = Call("invoice.read", id, null, () => client.OutgoingInvoices.GetAsync(id), id);
            if (response?.Item != null)
                result.Add(ToState(response.Item));
        }
        return result;
    }

    public static OutgoingInvoice ToInvoice(ErpInvoiceRequest r, ErpTargetSpec target)
    {
        if (r == null)
            throw new ArgumentNullException(nameof(r));
        if (r.Lines == null || r.Lines.Count == 0)
            throw new BusinessException(Texts.Format(App.Translations.Integrations.InvoiceHasLine, r.ExternalId));
        var currency = CurrencyOf(r.Currency);
        var lines = r.Lines.Select(l =>
        {
            var rate = l.VatRate ?? r.VatRate;
            var net = Math.Round(l.Quantity * l.UnitPrice, 2);
            var tax = r.VatApplicable ? Math.Round(net * rate / 100m, 2) : 0m;
            return new LineItem
            {
                ExternalId = Empty(l.ExternalId),
                Description = l.Name,
                Note = Empty(l.Description),
                Quantity = l.Quantity,
                UnitPrice = l.UnitPrice,
                Unit = UnitOf(string.IsNullOrWhiteSpace(l.Unit) ? target?.DefaultUnitOfMeasure : l.Unit),
                TaxRate = r.VatApplicable ? rate : 0m,
                TaxType = TaxTypeOf(r.VatApplicable ? rate : 0m, r.VatApplicable),
                TotalPriceWithoutTax = net,
                TotalTaxAmount = tax,
                TotalPriceWithTax = net + tax,
            };
        }).ToList();
        var totalNet = lines.Sum(l => l.TotalPriceWithoutTax ?? 0m);
        var totalTax = lines.Sum(l => l.TotalTaxAmount ?? 0m);
        return new OutgoingInvoice
        {
            ExternalId = r.ExternalId,
            Partner = new FaktContact { Id = Empty(r.CustomerId), ExternalId = Empty(r.CustomerExternalId), Name = r.Customer?.Name },
            Data = new InvoiceData
            {
                IssueDate = r.IssueDate.Date,
                TaxableDate = r.IssueDate.Date,
                DueDate = r.DueDate.Date,
                Currency = currency,
                Description = r.Description,
                Note = Empty(r.Note),
                VatApplicable = r.VatApplicable,
                PaymentMeans = PaymentMeans.CreditTransfer,
                InvoiceDocumentType = InvoiceDocumentType.Invoice,
                DocumentState = DocumentState.OutgoingIssued,
                PaymentStatus = InvoicePaymentStatus.Unpaid,
                TotalAmountWithoutTax = totalNet,
                TaxTotalAmount = totalTax,
                TotalAmountWithTax = totalNet + totalTax,
            },
            LineItems = lines,
            AutoAssignBankAccount = true,
            AutoAssignInvoiceNumber = true,
        };
    }

    public static ErpInvoiceState ToState(Invoice invoice)
    {
        var data = invoice?.Data;
        var status = data?.PaymentStatus.HasValue == true
            ? InvoicePaymentStatusMap.Map[data.PaymentStatus.Value].Code
            : data?.DocumentState.HasValue == true ? DocumentStateMap.Map[data.DocumentState.Value].Code : "";
        return new ErpInvoiceState
        {
            Id = invoice?.Id ?? "",
            ExternalId = invoice?.ExternalId ?? "",
            Number = data?.DocumentNumber ?? "",
            Status = status,
            DueDate = data?.DueDate,
            PaidDate = data?.PaidDate,
            Total = data?.TotalAmountWithTax ?? 0m,
            AmountPaid = data?.AmountPaid,
        };
    }

    public ErpChangeSet ParsePush(string body) => ParseInvoicePush(body);

    public static ErpChangeSet ParseInvoicePush(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        var invoice = JsonSerializer.Deserialize<Invoice>(body, FaktAppJson.Build());
        if (invoice == null || (string.IsNullOrEmpty(invoice.Id) && string.IsNullOrEmpty(invoice.ExternalId)))
            return null;
        var set = new ErpChangeSet { Until = DateTime.Now };
        set.Invoices.Add(ToState(invoice));
        return set;
    }

    public static Country? CountryOf(string isoCode)
    {
        var code = (isoCode ?? "").Trim().ToUpperInvariant();
        if (code.Length != 2)
            return null;
        var match = CountryMap.Map.FirstOrDefault(x => string.Equals(x.Value.CountryCode, code, StringComparison.OrdinalIgnoreCase));
        return match.Value == null ? (Country?)null : match.Key;
    }

    public static FaktCurrency CurrencyOf(string code)
    {
        var c = (code ?? "").Trim().ToUpperInvariant();
        var match = CurrencyMap.Map.FirstOrDefault(x => string.Equals(x.Value.Code, c, StringComparison.OrdinalIgnoreCase));
        if (match.Value == null)
            throw new BusinessException(Texts.Format(App.Translations.Integrations.FaktappDoesKnowCurrency, code));
        return match.Key;
    }

    public static Unit UnitOf(string text)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0)
            return Unit.Piece;
        if (t.Equals("hod", StringComparison.OrdinalIgnoreCase) || t.Equals("hodina", StringComparison.OrdinalIgnoreCase))
            return Unit.Hour;
        if (t.Equals("pcs", StringComparison.OrdinalIgnoreCase) || t.Equals("kus", StringComparison.OrdinalIgnoreCase) || t.Equals("ks", StringComparison.OrdinalIgnoreCase) || t.Equals("pc", StringComparison.OrdinalIgnoreCase))
            return Unit.Piece;
        if (t.Equals("month", StringComparison.OrdinalIgnoreCase) || t.Equals("měsíc", StringComparison.OrdinalIgnoreCase) || t.Equals("mesic", StringComparison.OrdinalIgnoreCase))
            return Unit.Month;
        var match = UnitMap.Map.FirstOrDefault(x =>
            string.Equals(x.Value.Shortcut, t, StringComparison.OrdinalIgnoreCase)
            || string.Equals(x.Value.CzechShortcut, t, StringComparison.OrdinalIgnoreCase)
            || string.Equals(x.Value.Name, t, StringComparison.OrdinalIgnoreCase)
            || string.Equals(x.Value.Code, t, StringComparison.OrdinalIgnoreCase));
        return match.Value == null ? Unit.Piece : match.Key;
    }

    public static TaxType TaxTypeOf(decimal rate, bool vatApplicable)
    {
        if (!vatApplicable)
            return TaxType.VatReverseCharge;
        if (rate == 21m) return TaxType.StandardRate21;
        if (rate == 19m) return TaxType.StandardRate19;
        if (rate == 12m) return TaxType.StandardRateReduced12;
        if (rate == 7m) return TaxType.StandardRateReduced7;
        if (rate == 0m) return TaxType.ZeroRateGoods;
        return TaxType.Unknown;
    }

    private T Call<T>(string operation, string label, object request, Func<Task<T>> send, string addressedId = null)
    {
        var entry = new ErpApiCall { Operation = operation, Target = label, Request = Serialize(request), ErpId = addressedId };
        var watch = Stopwatch.StartNew();
        try
        {
            var result = Wait(send());
            entry.Response = Serialize(result);
            var success = result == null || ReadSuccess(result, out var message);
            if (!success)
            {
                ReadSuccess(result, out var why);
                throw new BusinessException(Texts.Format(App.Translations.Integrations.FaktappRefused, operation, label, why));
            }
            if (result != null)
                entry.ErpId ??= ReadId(result);
            return result;
        }
        catch (FaktAppApiException ex)
        {
            entry.Response = ex.ResponseBody;
            entry.Error = ex.Message;
            if (ex.StatusCode == HttpStatusCode.Unauthorized || ex.StatusCode == HttpStatusCode.Forbidden)
                throw new BusinessException(Texts.Format(App.Translations.Integrations.FaktappRefusedApiKeyErp, target.Code));
            if ((int)ex.StatusCode >= 500 || ex.StatusCode == HttpStatusCode.RequestTimeout || ex.StatusCode == HttpStatusCode.TooManyRequests)
                throw new ErpRetryableException($"FaktApp at {target.Url} failed {operation} ({label}) with {(int)ex.StatusCode}.", ex);
            throw new BusinessException(Texts.Format(App.Translations.Integrations.FaktappRefused2, operation, label, (int)ex.StatusCode, Shorten(ex.ResponseBody)));
        }
        catch (FaktAppClientException ex)
        {
            entry.Error = $"{ex.GetType().Name}: {ex.Message}";

            throw new ErpRetryableException($"FaktApp at {target.Url} did not answer {operation} ({label}): {ex.InnerException?.Message ?? ex.Message}", ex);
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
                throw new ErpRetryableException($"FaktApp at {target.Url} did not answer {operation} ({label}): {ex.Message}", ex);
            throw new BusinessException(Texts.Format(App.Translations.Integrations.FaktappCallFailed, operation, label, target.Url, ex.Message));
        }
        finally
        {
            entry.DurationMs = watch.ElapsedMilliseconds;
            try { log?.Invoke(entry); } catch {   }
        }
    }

    private static bool ReadSuccess(object result, out string message)
    {
        message = null;
        var type = result.GetType();
        var success = type.GetProperty("Success")?.GetValue(result) as bool?;
        message = type.GetProperty("Message")?.GetValue(result) as string;
        return success != false;
    }

    private static string ReadId(object result)
    {
        var item = result.GetType().GetProperty("Item")?.GetValue(result);
        return item?.GetType().GetProperty("Id")?.GetValue(item) as string;
    }

    private static T Wait<T>(Task<T> task)
    {
        try { return task.GetAwaiter().GetResult(); }
        catch (AggregateException ex) when (ex.InnerException != null) { throw ex.InnerException; }
    }

    private static string Empty(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string Shorten(string text) => string.IsNullOrEmpty(text) ? "" : text.Length <= 300 ? text : text.Substring(0, 300) + "…";

    private static string Serialize(object value)
    {
        try { return value == null ? "" : JsonSerializer.Serialize(value, value.GetType(), Json); }
        catch (Exception ex) { return $"(not serializable: {ex.Message})"; }
    }
}
#endif
