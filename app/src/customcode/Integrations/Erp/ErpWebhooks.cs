namespace Closeveo;

using System;
using System.Linq;

public record ErpWebhookPayload(string TargetCode, Guid? TenantId = null) : ITenantPayload;

public static class ErpWebhooks
{

    public static Jetveo.Runtime.Api.Data.BusinessUser Authenticate(AppDatabase db, string key)
    {
        var target = ApiAuth.LooksLikeToken(key) ? TargetByToken(db, key) : TargetByWebhookKey(db, key);
        if (target == null)
            return null;
        var tenant = target.TenantEntity;
        return App.Security.TechnicalUsers.FaktApp.WithPayload(new ErpWebhookPayload(target.Code, tenant?.Id));
    }

    public static ErpTargetSpec TargetByToken(AppDatabase db, string token)
    {
        var tenant = ApiAuth.Authenticate(db, token, ApiTokenType.PARTNER);
        if (tenant == null)
            return null;
        var tenantId = tenant.Id;
        var rows = db.ErpTargetSet.Where(t => t.Tenant.Id == tenantId).ToList()
            .Where(t => t.Enabled && string.Equals((t.Adapter ?? "").Trim(), ErpTargets.AdapterFaktApp, StringComparison.OrdinalIgnoreCase)).ToList();
        return rows.Count == 1 ? ErpTargets.Of(rows[0]) : null;
    }

    public static ErpTargetSpec TargetByWebhookKey(AppDatabase db, string key)
    {
        var k = (key ?? "").Trim();
        if (k.Length == 0)
            return null;
        var match = db.ErpTargetSet.ToList().Where(t => t.Enabled && string.Equals((t.WebhookKey ?? "").Trim(), k, StringComparison.Ordinal)).ToList();
        return match.Count == 1 ? ErpTargets.Of(match[0]) : null;
    }

    public static FlowErpExporter.ManualExportResult HandleInvoice(AppDatabase db, string body, object userPayload)
    {
        var code = (userPayload as ErpWebhookPayload)?.TargetCode ?? "";
        FlowErpExporter.ManualExportResult result;
        string externalId = "", reference = "invoice";
        var callerTenantId = (userPayload as ErpWebhookPayload)?.TenantId;
        using var language = Texts.For(callerTenantId.HasValue ? db.TenantSet.FirstOrDefault(t => t.Id == callerTenantId.Value) : null);
        try
        {
            var target = ErpTargets.ByCode(db, code) ?? throw new BusinessException(Texts.Format(App.Translations.Integrations.ErpWebhookNoTarget, code));
            var adapter = ErpAdapters.Create(target);
            var receiver = ErpAdapters.Require<IPushReceiver>(adapter, target);
            var set = receiver.ParsePush(body) ?? throw new BusinessException(App.Translations.Integrations.ErpWebhookNotInvoice);
            externalId = set.Invoices.Select(i => i.ExternalId).FirstOrDefault(x => !string.IsNullOrEmpty(x)) ?? set.Invoices.Select(i => i.Id).FirstOrDefault() ?? "";
            var report = new ErpPull.Report();

            var callerTenant = (userPayload as ErpWebhookPayload)?.TenantId;
            if (callerTenant.HasValue)
            {
                var foreign = set.Invoices.Select(i => ErpLedger.FindByErpId(db, target.System, ErpLedger.KindInvoice, i.Id))
                    .Where(r => r != null && r.Tenant != null && r.Tenant.Id != callerTenant.Value).ToList();
                if (foreign.Count > 0)
                    throw new BusinessException(App.Translations.Integrations.ErpWebhookOtherTenant);
            }
            ErpPull.ApplyInvoices(db, target.System, set.Invoices, report);
            var row = set.Invoices.Select(i => ErpLedger.FindByErpId(db, target.System, ErpLedger.KindInvoice, i.Id)
                    ?? (ErpExternalId.LocalIdOf(ErpLedger.KindInvoice, i.ExternalId) is string key ? ErpLedger.Find(db, target.System, ErpLedger.KindInvoice, key) : null))
                .FirstOrDefault(r => r != null);
            if (row?.Deal != null && !string.IsNullOrWhiteSpace(row.Deal.DealNumber))
                reference = row.Deal.DealNumber;
            result = new FlowErpExporter.ManualExportResult { Success = true, Message = report.Changes.Count == 0 ? App.Translations.Integrations.ErpUpToDate : Texts.Format(App.Translations.Integrations.ErpUpdated, report) };
        }
        catch (System.Text.Json.JsonException ex)
        {
            result = new FlowErpExporter.ManualExportResult { Success = false, Message = Texts.Format(App.Translations.Integrations.ErpWebhookNotJson, ex.Message) };
        }
        catch (BusinessException ex)
        {
            result = new FlowErpExporter.ManualExportResult { Success = false, Message = ex.Message };
        }
        catch (Exception ex)
        {
            App.Log.Error($"ErpWebhooks: the invoice webhook of '{code}' failed", ex);
            result = new FlowErpExporter.ManualExportResult { Success = false, Message = $"{ex.GetType().Name}: {ex.Message}" };
        }
        FlowErpExporter.WritePushHistory(db, string.IsNullOrEmpty(code) ? "FaktApp" : code, "push.invoice", externalId, reference, body, result, 0);
        App.Log.Info($"ErpWebhooks: invoice webhook of '{code}': {result.Message}");
        return result;
    }
}
