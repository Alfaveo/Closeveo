namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

public static class ErpOperations
{
    public const string DealExport = "deal.export";
    public const string DealCancel = "deal.cancel";
    public const string CompanySync = "company.sync";
    public const string PricelistPublish = "pricelist.publish";
    public const string InvoiceOneOff = "invoice.oneoff";
    public const string InvoiceRecurring = "invoice.recurring";
    public const string ApplicationCreate = "application.create";
    public const string ProjectCreate = "project.create";

    public static readonly string[] All = { DealExport, DealCancel, CompanySync, PricelistPublish, InvoiceOneOff, InvoiceRecurring, ApplicationCreate, ProjectCreate };

    public static bool IsKnown(string operation) => Array.IndexOf(All, (operation ?? "").Trim().ToLowerInvariant()) >= 0;

    public static string RootOf(string operation)
    {
        switch ((operation ?? "").Trim().ToLowerInvariant())
        {
            case CompanySync: return "company";
            case PricelistPublish: return "product";
            case ProjectCreate: return "activity";
            default: return "deal";
        }
    }

    public static ErpCapabilities Needs(string operation)
    {
        switch ((operation ?? "").Trim().ToLowerInvariant())
        {
            case DealExport: return ErpCapabilities.CustomersOut;
            case DealCancel: return ErpCapabilities.None;
            case CompanySync: return ErpCapabilities.CustomersOut;
            case PricelistPublish: return ErpCapabilities.CatalogueOut | ErpCapabilities.PriceListsOut;
            case InvoiceOneOff: return ErpCapabilities.InvoicesOut;
            case InvoiceRecurring: return ErpCapabilities.RecurringOut;
            case ApplicationCreate: return ErpCapabilities.Applications;
            case ProjectCreate: return ErpCapabilities.Applications;
            default: return (ErpCapabilities)~0;
        }
    }

    public sealed class Options
    {

        public bool Confirm;

        public List<long> Groups = new List<long>();

        public string Document = "";

        public bool Resend;

        public string Kind = "";
        public bool Billable;
        public decimal Hours;
        public string Owner = "";

        public string DoneTemplate = "";

        public bool CloseOnResolved;

        public static Options Parse(string json)
        {
            var o = new Options();
            if (string.IsNullOrWhiteSpace(json))
                return o;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return o;
                if (root.TryGetProperty("confirm", out var c) && (c.ValueKind == JsonValueKind.True || c.ValueKind == JsonValueKind.False))
                    o.Confirm = c.GetBoolean();
                if (root.TryGetProperty("groups", out var g) && g.ValueKind == JsonValueKind.Array)
                    foreach (var item in g.EnumerateArray())
                        if (item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out var n))
                            o.Groups.Add(n);
                if (root.TryGetProperty("document", out var d) && d.ValueKind == JsonValueKind.String)
                    o.Document = (d.GetString() ?? "").Trim().ToUpperInvariant();
                if (root.TryGetProperty("resend", out var rs) && (rs.ValueKind == JsonValueKind.True || rs.ValueKind == JsonValueKind.False))
                    o.Resend = rs.GetBoolean();
                if (root.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String)
                    o.Kind = (k.GetString() ?? "").Trim().ToUpperInvariant();
                if (root.TryGetProperty("billable", out var b) && (b.ValueKind == JsonValueKind.True || b.ValueKind == JsonValueKind.False))
                    o.Billable = b.GetBoolean();
                if (root.TryGetProperty("hours", out var h) && h.ValueKind == JsonValueKind.Number && h.TryGetDecimal(out var hours))
                    o.Hours = hours;
                if (root.TryGetProperty("owner", out var ow) && ow.ValueKind == JsonValueKind.String)
                    o.Owner = (ow.GetString() ?? "").Trim();
                if (root.TryGetProperty("doneTemplate", out var dt) && dt.ValueKind == JsonValueKind.String)
                    o.DoneTemplate = (dt.GetString() ?? "").Trim();
                if (root.TryGetProperty("onResolved", out var or) && or.ValueKind == JsonValueKind.String)
                    o.CloseOnResolved = string.Equals((or.GetString() ?? "").Trim(), "close", StringComparison.OrdinalIgnoreCase);
                return o;
            }
            catch (JsonException ex)
            {
                throw new BusinessException(Texts.Format(App.Translations.Integrations.StepOptionsJson, ex.Message));
            }
        }

        public static string Validate(string json)
        {
            try
            {
                var o = Parse(json);
                if (o.Hours < 0)
                    return Texts.Format(App.Translations.Integrations.OpHoursNegative, o.Hours);
                return o.Document.Length > 0 && o.Document != "ORDER" && o.Document != "OFFER" ? Texts.Format(App.Translations.Integrations.OpDocumentOrderOffer, o.Document) : null;
            }
            catch (BusinessException ex)
            {
                return ex.Message;
            }
        }
    }

    public sealed class OperationResult
    {
        public bool Success;

        public bool Skipped;
        public bool AlreadyDone;
        public bool RetryLater;
        public int Created;
        public string Message = "";

        public string Summary = "";
        public string Operation = "";
        public string Target = "";

        public static OperationResult Skip(string message) => new OperationResult { Success = true, Skipped = true, Message = message };
        public static OperationResult Fail(string message) => new OperationResult { Success = false, Message = message };
        public static OperationResult Retry(string message) => new OperationResult { Success = false, RetryLater = true, Message = message };
    }

    public static OperationResult Execute(AppDatabase db, ErpTargetSpec target, string operation, object root, Options options, Activity audit)
    {
        options ??= new Options();
        var op = (operation ?? "").Trim().ToLowerInvariant();
        var activity = root as Activity;
        var deal = root as Deal ?? activity?.Deal;
        var company = root as Company ?? deal?.Company;
        var product = root as Product ?? deal?.Product;
        var reference = deal?.DealNumber ?? company?.Name ?? product?.Name ?? "";

        using var language = Texts.For(deal?.Tenant ?? activity?.Tenant ?? target?.TenantEntity);

        OperationResult result;
        if (!IsKnown(op))
            result = OperationResult.Fail(Texts.Format(App.Translations.Integrations.OpUnknownOneOf, operation, string.Join(", ", All)));
        else if (target == null)
            result = OperationResult.Skip(NoTargetMessage(op, deal, company, product));
        else if (ErpTargets.TenantMismatch(db, target, deal, root as Company) is string foreignTenant)
            result = OperationResult.Fail(foreignTenant);
        else
        {
            var calls = new List<ErpApiCall>();
            try
            {
                var adapter = ErpAdapters.Create(target, ErpSync.HistoryWriter(db, deal, audit, target.Code, reference));
                result = Run(db, target, adapter, op, deal, company, product, activity, options);
            }
            catch (ErpRetryableException ex)
            {
                result = OperationResult.Retry($"{Label(deal, company, product)}: {ex.Message}");
            }
            catch (BusinessException ex)
            {
                result = OperationResult.Fail($"{Label(deal, company, product)}: {ex.Message}");
            }
            catch (Exception ex)
            {
                App.Log.Error($"ErpOperations: {op} on {target.Code} for '{reference}' failed", ex);
                result = OperationResult.Fail($"{Label(deal, company, product)}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        result.Operation = op;
        result.Target = target?.Code ?? "";
        if (audit != null && !ApiStepRunner.IsApiStep(audit.DefaultActivity))
            RecordOutcome(db, audit, result);
        if (result.Success)
            App.Log.Info($"ErpOperations: {op} on {result.Target}: {result.Message}");
        else
            App.Log.Warning($"ErpOperations: {op} on {result.Target} did not run: {result.Message}");
        return result;
    }

    private static OperationResult Run(AppDatabase db, ErpTargetSpec target, IErpAdapter adapter, string op, Deal deal, Company company, Product product, Activity activity, Options options)
    {
        var today = DateTime.Today;
        switch (op)
        {
            case DealExport:
                {
                    if (deal == null)
                        return OperationResult.Fail(App.Translations.Integrations.DealExportNeedsDeal);
                    var mixed = MixedTargets(db, deal, target);
                    if (mixed != null)
                        return OperationResult.Fail(mixed);
                    var r = ErpSync.ExportDeal(db, deal, adapter, today, ErpTargets.EffectiveDeliveryApp(deal), target, options);
                    return new OperationResult { Success = true, AlreadyDone = r.AlreadyExported, Created = r.OrdersCreated + r.OffersCreated, Message = r.Message, Summary = r.Summary };
                }
            case DealCancel:
                {
                    if (deal == null)
                        return OperationResult.Fail(App.Translations.Integrations.DealCancelNeedsDeal);
                    var parts = new List<string>();
                    if (adapter is IOrderDocuments)
                        parts.Add(ErpSync.CancelDeal(db, deal, adapter).Message);
                    var ended = ErpInvoicing.EndPlans(db, deal, adapter.SystemName);
                    if (ended > 0)
                        parts.Add(Texts.Format(App.Translations.Integrations.OpPlansEnded, ended));
                    if (parts.Count == 0)
                        parts.Add(Texts.Format(App.Translations.Integrations.OpNothingOpen, ErpMapper.DealLabel(deal), target.Label));
                    return new OperationResult { Success = true, Message = string.Join(" ", parts) };
                }
            case CompanySync:
                {
                    if (company == null)
                        return OperationResult.Fail(App.Translations.Integrations.CompanySyncNeedsCompany);
                    var r = ErpSync.SyncCompany(db, company, adapter);
                    return new OperationResult { Success = true, Message = r.Message, Summary = r.Summary };
                }
            case PricelistPublish:
                {
                    if (product == null)
                        return OperationResult.Fail(App.Translations.Integrations.PricelistPublishNeedsProduct);
                    var r = ErpSync.PublishPriceList(db, product, adapter);
                    return new OperationResult { Success = true, Message = r.Message, Summary = r.Summary };
                }
            case InvoiceOneOff:
                {
                    if (deal == null)
                        return OperationResult.Fail(App.Translations.Integrations.InvoiceOneoffNeedsDeal);
                    var r = ErpInvoicing.OneOff(db, deal, target, adapter, today);
                    return new OperationResult { Success = true, AlreadyDone = r.AlreadyDone, Created = r.Created, Message = r.Message, Summary = r.Summary };
                }
            case InvoiceRecurring:
                {
                    if (deal == null)
                        return OperationResult.Fail(App.Translations.Integrations.InvoiceRecurringNeedsDeal);
                    var r = ErpInvoicing.StartRecurring(db, deal, target, adapter, today);
                    return new OperationResult { Success = true, AlreadyDone = r.AlreadyDone, Created = r.Created, Message = r.Message, Summary = r.Summary };
                }
            case ApplicationCreate:
                {
                    if (deal == null)
                        return OperationResult.Fail(App.Translations.Integrations.ApplicationCreateNeedsDeal2);
                    return ErpApplications.Run(db, target, adapter, deal, options, today);
                }
            case ProjectCreate:
                {
                    if (activity == null || deal == null)
                        return OperationResult.Fail(App.Translations.Integrations.ProjectCreateNeedsActivityDeal3);
                    return ErpProjects.Run(db, target, adapter, activity, options);
                }
            default:
                return OperationResult.Fail(Texts.Format(App.Translations.Integrations.UnknownErpOperation, op));
        }
    }

    public static void RecordOutcome(AppDatabase db, Activity audit, OperationResult result)
    {
        if (audit == null)
            return;
        try
        {
            if (result.Success && !result.AlreadyDone && !result.Skipped)
            {
                audit.ActivitySummary = string.IsNullOrEmpty(result.Summary) ? audit.ActivitySummary : result.Summary;
                audit.ErrorMessage = "";
                if (result.Created > 0 && audit.ActivityState != ActivityState.CLOSE && audit.CanChangeState(ActivityState.CLOSE))
                    audit.ActivityState = ActivityState.CLOSE;
            }
            else if (result.Success)
                audit.ErrorMessage = $"{ActivityStatus.NoticeMarker} {result.Message}";
            else
                audit.ErrorMessage = result.Message;
            db.SaveChangesWithoutEventPropagation();
        }
        catch (Exception ex)
        {
            App.Log.Warning($"ErpOperations: could not record the outcome onto '{audit.Name}': {ex.Message}");
        }
    }

    public static string Preview(AppDatabase db, ErpTargetSpec target, string operation, object root, Options options)
    {
        options ??= new Options();
        var op = (operation ?? "").Trim().ToLowerInvariant();
        var activity = root as Activity;
        var deal = root as Deal ?? activity?.Deal;
        var company = root as Company ?? deal?.Company;
        var product = root as Product ?? deal?.Product;
        if (target == null)
            return NoTargetMessage(op, deal, company, product);
        try
        {
            switch (op)
            {
                case DealExport:
                    {
                        if (deal == null) return App.Translations.Integrations.DealExportNeedsDeal;
                        var mixed = MixedTargets(db, deal, target);
                        if (mixed != null) return mixed;
                        return ErpSync.PreviewExport(db, deal, target, DateTime.Today, options);
                    }
                case InvoiceOneOff:
                case InvoiceRecurring:
                    return deal == null ? Texts.Format(App.Translations.Integrations.OpNeedsDeal, op) : ErpInvoicing.Preview(db, deal, target, op, DateTime.Today);
                case DealCancel:
                    {
                        if (deal == null) return App.Translations.Integrations.DealCancelNeedsDeal;
                        var open = ErpLedger.OfDeal(db, target.System, deal, ErpLedger.KindOrder).Count(o => !ErpOrderStatus.IsFinal(o.State));
                        var plans = ErpLedger.OfDeal(db, target.System, deal, ErpInvoicing.KindRecurring).Count(r => r.State == ErpInvoicing.PlanActive);
                        return Texts.Format(App.Translations.Integrations.OpPreviewCancel, open, plans, target.Label);
                    }
                case CompanySync:
                    return company == null ? App.Translations.Integrations.CompanySyncNeedsCompany : Texts.Format(App.Translations.Integrations.OpPreviewCompanySync, company.Name, target.Label);
                case PricelistPublish:
                    return product == null ? App.Translations.Integrations.PricelistPublishNeedsProduct : Texts.Format(App.Translations.Integrations.OpPreviewPublish, product.Name, target.Label);
                case ApplicationCreate:
                    if (deal == null) return App.Translations.Integrations.ApplicationCreateNeedsDeal2;
                    if (!target.Can(ErpCapabilities.Applications)) return Texts.Format(App.Translations.Integrations.OpCannotCreateApplications, target.Label);
                    return ErpApplications.Preview(db, target, deal);
                case ProjectCreate:
                    if (activity == null || deal == null) return App.Translations.Integrations.ProjectCreateNeedsActivityDeal3;
                    if (!target.Can(ErpCapabilities.Applications)) return Texts.Format(App.Translations.Integrations.OpCannotCreateProjects, target.Label);
                    return ErpProjects.Preview(db, target, activity, options);
                default:
                    return Texts.Format(App.Translations.Integrations.OpUnknown, operation);
            }
        }
        catch (BusinessException ex)
        {
            return Texts.Format(App.Translations.Integrations.OpCannotRun, ex.Message);
        }
    }

    public static string MixedTargets(AppDatabase db, Deal deal, ErpTargetSpec target)
    {
        var foreign = new List<string>();
        var foreignTenants = new List<string>();
        var dealTenant = deal.Tenant;
        foreach (var item in db.DealItemSet.Where(i => i.Deal == deal).ToArray())
        {
            var lineProduct = item.PriceItem?.PriceTier?.Product;
            if (lineProduct == null)
                continue;
            var lineTenant = lineProduct.Tenant;
            if (dealTenant != null && lineTenant != null && lineTenant.Id != dealTenant.Id)
            {
                foreignTenants.Add($"'{item.Name}' ({lineProduct.Name} → {lineTenant.Code})");
                continue;
            }
            var own = ErpTargets.ForProduct(db, lineProduct, deal.Tenant);
            if (own == null || string.Equals(own.Code, target.Code, StringComparison.OrdinalIgnoreCase))
                continue;
            foreign.Add($"'{item.Name}' ({lineProduct.Name} → {own.Label})");
        }
        if (foreignTenants.Count > 0)
            return Texts.Format(App.Translations.Integrations.OpMixedTenants, ErpMapper.DealLabel(deal), dealTenant.Code, string.Join(", ", foreignTenants));
        if (foreign.Count == 0)
            return null;
        return Texts.Format(App.Translations.Integrations.OpMixedTargets, ErpMapper.DealLabel(deal), target.Label, string.Join(", ", foreign));
    }

    private static string NoTargetMessage(string op, Deal deal, Company company, Product product)
    {
        if (op == ApplicationCreate || op == ProjectCreate)
            return Texts.Format(App.Translations.Integrations.OpNoMakejTarget, deal != null ? Texts.Format(App.Translations.Integrations.OpLabelDeal, ErpMapper.DealLabel(deal)) : App.Translations.Integrations.OpLabelRecord);
        var what = Label(deal, company, product);
        return Texts.Format(op == InvoiceOneOff || op == InvoiceRecurring ? App.Translations.Integrations.OpNoTargetInvoiced : App.Translations.Integrations.OpNoTargetExported, what);
    }

    private static string Label(Deal deal, Company company, Product product) =>
        deal != null ? Texts.Format(App.Translations.Integrations.OpLabelDeal, ErpMapper.DealLabel(deal)) : company != null ? Texts.Format(App.Translations.Integrations.OpLabelCompany, company.Name) : product != null ? Texts.Format(App.Translations.Integrations.OpLabelProduct, product.Name) : App.Translations.Integrations.OpLabelRecord;
}
