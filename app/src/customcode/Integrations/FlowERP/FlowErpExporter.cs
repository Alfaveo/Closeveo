namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class FlowErpExporter
{

    public const string ExportActivityName = "Export to ERP";
    private static readonly string[] LegacyExportActivityNames = { "Export to FlowERP", "Export do FlowERP" };

    private const string WonStageCode = "7WON";

    public sealed class ManualExportResult
    {
        public bool Success;
        public bool AlreadySent;
        public string Message = "";
    }

    public sealed class QueueResult
    {
        public bool Success;
        public bool RetryLater;
        public string Message = "";
    }

    public static ManualExportResult ExportDealWithAudit(AppDatabase db, Deal deal)
    {
        if (deal == null)
            return Failed(App.Translations.Integrations.NoDealToExport);

        var stage = deal.DealStage?.Code;
        if (stage != WonStageCode)
            return Failed(Texts.Format(App.Translations.Integrations.NotWonStage, ErpMapper.DealLabel(deal), stage ?? "-", WonStageCode));

        var target = ErpTargets.ForDeal(db, deal);
        if (target == null)
            return Failed(NotConfigured(deal.Product));

        var run = RunExport(db, deal, target);
        if (run.RetryLater)
        {

            EngineQueue.Enqueue(db, EngineQueue.KindCommand, EngineQueue.CmdErpExport, EnsureAuditActivity(db, deal, ErpOperations.DealExport),
                runAt: DateTime.Now.AddSeconds(EngineQueue.ErpRetrySeconds[0]));
            return new ManualExportResult { Success = true, Message = run.Message + " The export finishes automatically in a moment." };
        }
        return new ManualExportResult { Success = run.Success, AlreadySent = run.AlreadyDone, Message = run.Message };
    }

    public static ManualExportResult SyncCompany(AppDatabase db, Company company)
    {
        if (company == null)
            return Failed(App.Translations.Integrations.NoCompanyToSync);
        var targets = ErpTargets.ForCompany(db, company);
        if (targets.Count == 0)
            return Failed($"'{company.Name}' is not in any ERP yet - it gets there with the export of its first won deal.");
        var messages = new List<string>();
        var ok = true;
        foreach (var target in targets)
        {
            var r = ErpOperations.Execute(db, target, ErpOperations.CompanySync, company, null, null);
            ok &= r.Success;
            messages.Add(targets.Count == 1 ? r.Message : $"{target.Code}: {r.Message}");
        }
        return new ManualExportResult { Success = ok, Message = string.Join(" ", messages) };
    }

    public static bool HasOpenOrders(AppDatabase db, Deal deal)
    {
        if (deal == null)
            return false;
        try
        {
            return db.ErpLinkSet.Where(l => l.Deal == deal && l.Kind == ErpLedger.KindOrder).ToList().Any(o => !ErpOrderStatus.IsFinal(o.State));
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static ManualExportResult CancelDeal(AppDatabase db, Deal deal)
    {
        if (deal == null)
            return Failed(App.Translations.Integrations.NoDealToCancel);
        var target = ErpTargets.ForDeal(db, deal);
        if (target == null)
            return Failed(NotConfigured(deal.Product));
        var r = ErpOperations.Execute(db, target, ErpOperations.DealCancel, deal, null, EnsureAuditActivity(db, deal, ErpOperations.DealCancel));
        return new ManualExportResult { Success = r.Success, Message = r.Message };
    }

    public static ManualExportResult Invoice(AppDatabase db, Deal deal, string operation)
    {
        if (deal == null)
            return Failed(App.Translations.Integrations.NoDealToInvoice);
        var target = ErpTargets.ForDeal(db, deal);
        if (target == null)
            return Failed(NotConfigured(deal.Product));
        var audit = EnsureAuditActivity(db, deal, operation);
        var r = ErpOperations.Execute(db, target, operation, deal, null, audit);
        return new ManualExportResult { Success = r.Success, AlreadySent = r.AlreadyDone, Message = r.Message };
    }

    public static void OnDealWon(AppDatabase db, Deal deal)
    {
        try
        {
            if (deal == null || deal.DealStage?.Code != WonStageCode)
                return;
            var target = ErpTargets.ForDeal(db, deal);
            if (target == null || !target.AutoExportOnWon)
                return;
            if (!target.Can(ErpCapabilities.Orders))
                return;
            if (HasApiStep(db, deal, ErpOperations.DealExport))
                return;
            if (ErpLedger.OfDeal(db, target.System, deal, ErpLedger.KindOrder).Any())
                return;

            EngineQueue.Enqueue(db, EngineQueue.KindCommand, EngineQueue.CmdErpExport, EnsureAuditActivity(db, deal, ErpOperations.DealExport),
                detail: $"Export {deal.DealNumber} to {target.Code}");
        }
        catch (Exception ex)
        {
            App.Log.Error($"FlowErpExporter: could not queue the export of deal '{deal?.DealNumber}'", ex);
        }
    }

    public static void OnDealChanged(AppDatabase db, Deal deal)
    {
        if (deal == null)
            return;
        if (deal.DealStage?.Code == WonStageCode)
        {
            OnDealWon(db, deal);
            return;
        }

        try
        {
            if (!HasOpenOrders(db, deal))
                return;
            var audit = FindExportActivity(db, deal);
            if (audit != null && Texts.StartsWithAny(audit.ErrorMessage, () => App.Translations.Integrations.ErpLeftWon))
                return;

            using var language = Texts.For(deal.Tenant);
            var message = App.Translations.Integrations.ErpLeftWon + " " + App.Translations.Integrations.ErpLeftWonHint;
            if (audit != null)
                Note(db, audit, message);
            ErpNotes.Add(db, deal, App.Translations.Integrations.ErpOrdersStillOpen, message, needsAttention: true);
        }
        catch (Exception ex)
        {
            App.Log.Error($"FlowErpExporter: could not check the ERP orders of deal '{deal.DealNumber}'", ex);
        }
    }

    public static QueueResult ExportFromQueue(AppDatabase db, Activity audit)
    {
        var deal = audit?.Deal;
        using var language = Texts.For(audit?.Tenant ?? deal?.Tenant);
        if (deal == null)
            return new QueueResult { Message = App.Translations.Integrations.ErpAuditNoDeal };
        if (deal.DealStage?.Code != WonStageCode)
            return new QueueResult { Message = Texts.Format(App.Translations.Integrations.ErpDealNoLongerWon, ErpMapper.DealLabel(deal), WonStageCode) };
        var target = ErpTargets.ForDeal(db, deal);
        if (target == null)
            return new QueueResult { Message = NotConfigured(deal.Product) };

        var run = RunExport(db, deal, target, audit);
        return new QueueResult { Success = run.Success, RetryLater = run.RetryLater, Message = run.Message };
    }

    public static string PullChanges(AppDatabase db, bool force = false)
    {
        var targets = ErpTargets.Enabled(db).Where(t => t.Can(ErpCapabilities.ChangesFeed) && (force || t.SyncFromErp)).ToList();
        if (targets.Count == 0)
            return App.Translations.Integrations.ErpSyncOff;

        var parts = new List<string>();
        Exception first = null;
        foreach (var target in targets)
        {
            var calls = new List<ErpApiCall>();
            using var language = Texts.For(target.TenantEntity);
            try
            {
                var adapter = ErpAdapters.Create(target, calls.Add);
                var feed = ErpAdapters.Require<IChangesFeed>(adapter, target);
                var report = ErpPull.Run(db, feed, DateTime.Today);
                if (report.Changes.Count > 0)
                {
                    WriteCalls(db, calls, target.Code, "pull");
                    App.Log.Info($"FlowErpExporter: pulled from {target.Code} - {report}");
                }
                if (report.Changes.Count > 0)
                    parts.Add(targets.Count == 1 ? report.ToString() : $"{target.Code}: {report}");
            }
            catch (Exception ex)
            {
                WriteCalls(db, calls, target.Code, "pull");
                first ??= ex;
                parts.Add(Texts.Format(App.Translations.Integrations.ErpTargetFailed, target.Code, ex.Message));
            }
        }
        if (first != null && targets.Count == 1)
            throw first;
        return parts.Count == 0 ? new ErpPull.Report().ToString() : string.Join("; ", parts);
    }

    public static ManualExportResult HandlePush(AppDatabase db, string body) => HandlePush(db, body, null, false);

    public static ManualExportResult HandlePush(AppDatabase db, string body, Jetveo.Runtime.Api.Data.IBusinessContext ctx)
    {
        var payload = ctx?.User?.Payload as TenantPayload;
        return HandlePush(db, body, TenantContext.Current(db, ctx), payload?.TokenId != null);
    }

    public static ManualExportResult HandlePush(AppDatabase db, string body, Tenant caller, bool viaToken)
    {
        using var language = Texts.For(caller);
        string kind = "", erpId = "", changes = null, systemCode = "", tenantCode = "";
        var calls = new List<ErpApiCall>();
        ManualExportResult result;
        ErpTargetSpec target = null;
        try
        {
            using (var doc = System.Text.Json.JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body))
            {
                var root = doc.RootElement;
                kind = root.TryGetProperty("kind", out var k) ? (k.GetString() ?? "").Trim().ToLowerInvariant() : "";
                erpId = root.TryGetProperty("erpId", out var id) && id.ValueKind == System.Text.Json.JsonValueKind.String ? id.GetString() ?? "" : "";
                systemCode = root.TryGetProperty("system", out var s) && s.ValueKind == System.Text.Json.JsonValueKind.String ? s.GetString() ?? "" : "";
                tenantCode = root.TryGetProperty("tenant", out var tn) && tn.ValueKind == System.Text.Json.JsonValueKind.String ? (tn.GetString() ?? "").Trim() : "";
                if (root.TryGetProperty("changes", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.Object)
                    changes = c.GetRawText();
            }

            var refusal = PushRefusal(db, caller, viaToken, tenantCode, systemCode, out target);
            if (refusal != null)
            {
                result = Failed(refusal + " " + App.Translations.Integrations.ErpNothingReadOrWritten);
                target = null;
            }
            else if (kind != "all" && !Guid.TryParse(erpId, out _))
                result = Failed(Texts.Format(App.Translations.Integrations.ErpPushNoRecord, kind, erpId));
            else
            {
                ErpPull.Report report;
                var adapter = ErpAdapters.Create(target, calls.Add);
                if (changes != null)
                {
                    var receiver = ErpAdapters.Require<IPushReceiver>(adapter, target);
                    var set = receiver.ParsePush(changes) ?? throw new BusinessException(App.Translations.Integrations.PushCarriesReadableRecordState);
                    report = ErpPull.ApplyPushed(db, target.System, set, DateTime.Today, kind, erpId);
                }
                else
                {
                    var feed = ErpAdapters.Require<IChangesFeed>(adapter, target);
                    report = ErpPull.RunScoped(db, feed, DateTime.Today, kind, erpId);
                }
                result = new ManualExportResult
                {
                    Success = true,
                    Message = report.Changes.Count == 0 ? App.Translations.Integrations.ErpUpToDate : Texts.Format(App.Translations.Integrations.ErpUpdated, report),
                };
            }
        }
        catch (System.Text.Json.JsonException ex)
        {
            result = Failed(Texts.Format(App.Translations.Integrations.ErpPushNotJson, ex.Message));
        }
        catch (ErpRetryableException ex)
        {
            result = Failed(ex.Message + " " + App.Translations.Integrations.ErpTryAgainMoment);
        }
        catch (BusinessException ex)
        {
            result = Failed(ex.Message);
        }
        catch (Exception ex)
        {
            App.Log.Error($"FlowErpExporter: push {kind} {erpId} failed", ex);
            result = Failed($"{ex.GetType().Name}: {ex.Message}");
        }

        WritePushHistory(db, target?.Code ?? WebhookLog.SourceFlowErp, "push." + (string.IsNullOrEmpty(kind) ? "unknown" : kind), erpId, kind, body, result, calls.Count);
        App.Log.Info($"FlowErpExporter: push {kind} {erpId}: {result.Message}");
        return result;
    }

    internal static string PushRefusal(AppDatabase db, Tenant caller, bool viaToken, string tenantCode, string systemCode, out ErpTargetSpec target)
    {
        target = null;
        if (!viaToken || caller == null)
            return App.Translations.Integrations.ErpPushNeedsToken;
        if (string.IsNullOrWhiteSpace(tenantCode))
            return Texts.Format(App.Translations.Integrations.ErpPushNoTenant, caller.Code);
        if (!string.Equals(tenantCode, caller.Code, StringComparison.OrdinalIgnoreCase))
            return Texts.Format(App.Translations.Integrations.ErpPushOtherTenant, tenantCode, caller.Code);

        var own = ErpTargets.All(db)
            .Where(t => t.Enabled && string.Equals(t.Adapter, ErpTargets.AdapterFlowErp, StringComparison.OrdinalIgnoreCase))
            .Where(t => t.TenantEntity?.Id == caller.Id)
            .ToList();
        if (!string.IsNullOrWhiteSpace(systemCode))
        {
            var named = own.FirstOrDefault(t => string.Equals(t.Code, systemCode.Trim(), StringComparison.OrdinalIgnoreCase));
            if (named != null) { target = named; return null; }
            if (ErpTargets.ByCode(db, systemCode) != null && !string.Equals(systemCode.Trim(), ErpTargets.AdapterFlowErp, StringComparison.OrdinalIgnoreCase))
                return Texts.Format(App.Translations.Integrations.ErpPushTargetOtherTenant, systemCode, caller.Code);
        }
        if (own.Count == 1) { target = own[0]; return null; }
        return own.Count == 0
            ? Texts.Format(App.Translations.Integrations.ErpPushNoTarget, caller.Code)
            : Texts.Format(App.Translations.Integrations.ErpPushSeveralTargets, caller.Code, own.Count, string.Join(", ", own.Select(t => t.Code)));
    }

    public static void WritePushHistory(AppDatabase db, string source, string eventType, string externalId, string reference, string body, ManualExportResult result, int reads)
    {
        try
        {
            db.WebhookHistorySet.Add(new WebhookHistory
            {
                Source = source ?? "",
                ExternalId = externalId ?? "",
                EventType = eventType ?? "",
                Name = result.Message.Length > 200 ? result.Message.Substring(0, 200) : result.Message,
                Payload = System.Text.Json.JsonSerializer.Serialize(new { request = body, result = result.Message, reads }),
                ClientReferenceId = reference ?? "",
                ReceivedAt = DateTime.Now,
                State = result.Success ? "OK" : WebhookLog.Error(result.Message),
            });
            db.SaveChangesWithoutEventPropagation();
        }
        catch (Exception ex)
        {
            App.Log.Warning($"FlowErpExporter: could not log the push into WebhookHistory: {ex.Message}");
        }
    }

    private static void WriteCalls(AppDatabase db, List<ErpApiCall> calls, string source, string reference)
    {
        var writer = ErpSync.HistoryWriter(db, null, null, source, reference);
        foreach (var call in calls)
            writer(call);
    }

    private static ErpOperations.OperationResult RunExport(AppDatabase db, Deal deal, ErpTargetSpec target, Activity audit = null)
    {
        audit ??= FindExportActivity(db, deal);

        if (audit != null && (audit.ActivitySummary ?? "").Contains("\"offerNumber\"")
            && !ErpLedger.OfDeal(db, target.System, deal, ErpLedger.KindOrder).Any())
            return new ErpOperations.OperationResult
            {
                Success = true,
                AlreadyDone = true,
                Message = Texts.Format(App.Translations.Integrations.ExportedByPrevious, ErpMapper.DealLabel(deal), audit.Name),
            };

        audit ??= EnsureAuditActivity(db, deal, ErpOperations.DealExport);
        return ErpOperations.Execute(db, target, ErpOperations.DealExport, deal, null, audit);
    }

    public static Activity EnsureAuditActivity(AppDatabase db, Deal deal, string operation = ErpOperations.DealExport)
    {
        var step = FindApiStep(db, deal, operation);
        if (step != null)
            return step;
        var activity = operation == ErpOperations.DealExport ? FindExportActivity(db, deal) : FindAuditActivity(db, deal, AuditName(operation));
        if (activity != null)
            return activity;

        activity = db.ActivitySet.Add(new Activity { Name = AuditName(operation), AssignedTo = UserUtils.OwnerOrAdministrator(db, deal), Deal = deal });
        activity.Type = ActivityType.API;
        activity.StepVisibility = StepVisibility.SYSTEM;
        db.SaveChangesWithoutEventPropagation();
        return activity;
    }

    private static string AuditName(string operation)
    {
        switch (operation)
        {
            case ErpOperations.DealCancel: return "Cancel in ERP";
            case ErpOperations.InvoiceOneOff: return "Issue one-off invoice";
            case ErpOperations.InvoiceRecurring: return "Start recurring invoicing";
            default: return ExportActivityName;
        }
    }

    private static bool HasApiStep(AppDatabase db, Deal deal, string operation) => FindApiStep(db, deal, operation) != null;

    private static Activity FindApiStep(AppDatabase db, Deal deal, string operation) =>
        db.ActivitySet.Where(a => a.Deal == deal).ToArray()
            .FirstOrDefault(a => ApiStepRunner.IsApiStep(a.DefaultActivity) && string.Equals(ApiStepRunner.OperationOf(a.DefaultActivity), operation, StringComparison.OrdinalIgnoreCase));

    private static Activity FindExportActivity(AppDatabase db, Deal deal) =>
        db.ActivitySet
            .Where(a => a.Deal == deal)
            .ToArray()
            .FirstOrDefault(a => a.Type?.Code == "API" && StepRunner.IsPlainActivity(a.DefaultActivity)
                && (string.Equals((a.Name ?? "").Trim(), ExportActivityName, StringComparison.OrdinalIgnoreCase)
                    || LegacyExportActivityNames.Any(n => string.Equals((a.Name ?? "").Trim(), n, StringComparison.OrdinalIgnoreCase))));

    private static Activity FindAuditActivity(AppDatabase db, Deal deal, string name) =>
        db.ActivitySet.Where(a => a.Deal == deal).ToArray()
            .FirstOrDefault(a => a.Type?.Code == "API" && StepRunner.IsPlainActivity(a.DefaultActivity) && string.Equals((a.Name ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase));

    private static void Note(AppDatabase db, Activity audit, string message)
    {
        try
        {
            audit.ErrorMessage = message ?? "";
            db.SaveChangesWithoutEventPropagation();
        }
        catch (Exception ex)
        {
            App.Log.Warning($"FlowErpExporter: could not write the error onto '{audit?.Name}': {ex.Message}");
        }
    }

    private static string NotConfigured(Product product) =>
        product == null
            ? "No ERP target is configured - connect FlowERP in Settings › Modules or set an ERP target on the product."
            : $"Product '{product.Name}' has no ERP target - nothing is exported (set ErpTarget on the product or its parent, or connect FlowERP in Settings › Modules).";

    private static ManualExportResult Failed(string message) =>
        new ManualExportResult { Success = false, Message = message };
}
