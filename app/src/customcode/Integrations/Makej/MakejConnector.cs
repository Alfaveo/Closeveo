#if PARTNER_CLIENTS
namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Alfaveo.FlowErp.Client.Models.Partners;
using Alfaveo.FlowErp.Client.Serialization;

public sealed class MakejConnector : IApplications, IProjects
{
    public const ErpCapabilities Can = ErpCapabilities.Applications;

    internal static Func<ErpTargetSpec, string, string, (int Status, string Body)> TransportOverride = null;

    private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

    private readonly ErpTargetSpec target;
    private readonly Action<ErpApiCall> log;

    public MakejConnector(ErpTargetSpec target, Action<ErpApiCall> log = null)
    {
        this.target = target ?? throw new ArgumentNullException(nameof(target));
        this.log = log;
        if (TransportOverride == null)
        {
            if (string.IsNullOrWhiteSpace(target.Url) || !Uri.TryCreate(target.Url.Trim(), UriKind.Absolute, out _))
                throw new BusinessException(Texts.Format(App.Translations.Integrations.MakejTargetHasValidUrl, target.Label));
            if (string.IsNullOrWhiteSpace(target.ApiKey))
                throw new BusinessException(Texts.Format(App.Translations.Integrations.MakejTargetHasApiKey, target.Label));
        }
    }

    public string SystemName => target.Code;
    public ErpCapabilities Capabilities => Can;

    public void UpsertApplication(ErpApplicationData app)
    {
        var body = ToPartner(app);
        Send("application.upsert", PartnerEventPaths.ApplicationUpsert, app.Name, body, app.ExternalIds.FirstOrDefault());
    }

    public void UpsertEntitlement(ErpEntitlementData e)
    {
        var body = new EntitlementUpsert
        {
            ExternalId = e.ExternalId,
            ApplicationExternalId = e.ApplicationExternalIds.FirstOrDefault(),
            ApplicationExternalIds = e.ApplicationExternalIds.ToList(),
            Kind = e.Kind,
            Name = e.Name,
            Rate = e.Rate,
            Unit = Empty(e.Unit),
            Currency = Empty(e.Currency),
            Quantity = e.Quantity,
            BillingFrequency = Empty(e.BillingFrequency),
            ValidFrom = e.ValidFrom,
            ValidTo = e.ValidTo,
            Delivery = Empty(e.Delivery),
            SaleId = e.SaleId,
            OrderNumber = Empty(e.OrderNumber),
        };
        Send("entitlement.upsert", PartnerEventPaths.EntitlementUpsert, $"{e.Kind} {e.Name}", body, e.ExternalId);
    }

    public string CreateProject(ErpProjectData p)
    {
        var body = ToPartner(p);
        return Send("project.create", PartnerEventPaths.ProjectCreate, p.Name, body, p.ExternalIds.FirstOrDefault());
    }

    public static ProjectCreate ToPartner(ErpProjectData p) => new ProjectCreate
    {
        ExternalIds = p.ExternalIds.ToList(),
        ApplicationExternalId = p.ApplicationExternalIds.FirstOrDefault(),
        ApplicationExternalIds = p.ApplicationExternalIds.ToList(),
        Application = p.Application == null ? null : ToPartner(p.Application),
        Name = p.Name,
        Description = Empty(p.Description),
        Kind = p.Kind,
        Billable = p.Billable,
        Hours = p.Hours,
        Contact = string.IsNullOrWhiteSpace(p.ContactEmail) && string.IsNullOrWhiteSpace(p.ContactName) ? null
            : new ProjectContact { Name = Empty(p.ContactName), Email = Empty(p.ContactEmail) },
        Owner = Empty(p.Owner),
        RequestedBy = Empty(p.RequestedBy),
        DealNumber = Empty(p.DealNumber),
    };

    public static ApplicationUpsert ToPartner(ErpApplicationData app)
    {
        var approval = app.ApprovalContact;
        var contacts = app.Contacts.Select(c => Contact(c, ReferenceEquals(c, approval))).ToList();
        var company = app.Company == null ? null : new PartnerCompany
        {
            Name = app.Company.Name,
            Ico = Empty(app.Company.Ico),
            Vat = Empty(app.Company.Vat),
            Country = Empty(app.Company.Country),
            Language = Empty(app.Company.Language),
            PaymentDueDays = app.Company.PaymentDueDays,
            Email = Empty(app.Company.Email),
            Phone = Empty(app.Company.Phone),
            Billing = new PartnerAddress { Street = Empty(app.Company.Street), City = Empty(app.Company.City), Zip = Empty(app.Company.Zip) },
            Contacts = contacts,
        };
        if (company != null && !string.IsNullOrEmpty(app.CompanyExternalId))
            company.ExternalIds["closeveo"] = app.CompanyExternalId;
        return new ApplicationUpsert
        {
            ExternalIds = app.ExternalIds.ToList(),
            Name = app.Name,
            DeliveryApp = DeliveryApps.Makej,
            SaleId = app.SaleId,
            SaleNumber = Empty(app.SaleNumber),
            Company = company,
            ApprovalContact = approval == null ? null : Contact(approval, true),
        };
    }

    private static PartnerContact Contact(ErpContactData c, bool approval)
    {
        var roles = ContactRoles.Normalize(c.Roles);
        if (approval && !roles.Contains(ContactRoles.Approver))
            roles = ContactRoles.Normalize(roles.Concat(new[] { ContactRoles.Approver }));
        return new PartnerContact { Name = c.Name, Title = Empty(c.Title), Email = Empty(c.Email), Phone = Empty(c.Phone), Roles = roles };
    }

    private string Send(string operation, string path, string what, object body, string externalId)
    {
        var json = JsonSerializer.Serialize(body, body.GetType(), FlowErpJson.Options);
        var entry = new ErpApiCall { Operation = operation, Target = what ?? "", Request = json, ErpId = externalId ?? "" };
        var watch = Stopwatch.StartNew();
        try
        {
            var (status, answer) = Post(path, json);
            entry.Response = Clip(answer);
            if (status == 401 || status == 403)
                throw new BusinessException(Texts.Format(App.Translations.Integrations.MakejRefusedApiKeyTarget, target.Label, status));
            if (status == 404)
                throw new BusinessException(Texts.Format(App.Translations.Integrations.MakejHasEndpointHttpCheck, target.Url, path));
            if (status >= 500 || status == 408 || status == 429)
                throw new ErpRetryableException($"Makej at {target.Url} answered {operation} ({what}) with HTTP {status}.");
            if (status < 200 || status >= 300)
                throw new BusinessException(Texts.Format(App.Translations.Integrations.MakejRefusedHttp, operation, what, status, Clip(answer, 300)));

            var refusal = Refusal(answer);
            if (refusal != null)
                throw new BusinessException(Texts.Format(App.Translations.Integrations.MakejRefused, operation, what, refusal));
            return answer;
        }
        catch (HttpRequestException ex)
        {
            entry.Error = ex.Message;
            throw new ErpRetryableException($"Makej at {target.Url} did not answer {operation} ({what}): {ex.Message}", ex);
        }
        catch (System.Threading.Tasks.TaskCanceledException ex)
        {
            entry.Error = ex.Message;
            throw new ErpRetryableException($"Makej at {target.Url} did not answer {operation} ({what}) in time.", ex);
        }
        catch (Exception ex)
        {
            entry.Error = ex.Message;
            throw;
        }
        finally
        {
            entry.DurationMs = watch.ElapsedMilliseconds;
            try { log?.Invoke(entry); } catch {   }
        }
    }

    private (int Status, string Body) Post(string path, string json)
    {
        if (TransportOverride != null)
            return TransportOverride(target, path, json);
        var url = target.Url.Trim().TrimEnd('/') + "/" + path.TrimStart('/');
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        request.Headers.Add("jv-api-key", target.ApiKey.Trim());
        using var response = Http.SendAsync(request).GetAwaiter().GetResult();
        var answer = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        return ((int)response.StatusCode, answer);
    }

    public static string Refusal(string answer)
    {
        if (string.IsNullOrWhiteSpace(answer))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(answer);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            foreach (var p in root.EnumerateObject())
                if (string.Equals(p.Name, "success", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.False)
                {
                    foreach (var m in root.EnumerateObject())
                        if (string.Equals(m.Name, "message", StringComparison.OrdinalIgnoreCase) && m.Value.ValueKind == JsonValueKind.String)
                            return string.IsNullOrWhiteSpace(m.Value.GetString()) ? "no reason given" : m.Value.GetString();
                    return "no reason given";
                }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Empty(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Clip(string text, int max = 4000) => string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text.Substring(0, max) + "...";
}
#endif
