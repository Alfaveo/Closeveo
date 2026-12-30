namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

public static class ErpApplications
{
    public const string KindApplication = "APPLICATION";
    public const string KindEntitlement = "ENTITLEMENT";

    public static string ApplicationExternalId(Deal deal) => "closeveo:deal:" + deal.Id;

    public sealed class Plan
    {

        public string SkipReason;
        public string DeliveryApp;
        public ErpApplicationData Application;
        public List<(ErpDealLine Line, ErpEntitlementData Entitlement)> Entitlements = new List<(ErpDealLine, ErpEntitlementData)>();
        public string Note = "";

        public string Fingerprint() => ErpFingerprint.Of(new[] { Application?.Name, Application?.Company?.Fingerprint(), Application?.ApprovalContact?.Name }
            .Concat(Application?.Contacts.Select(c => c.Fingerprint()) ?? Enumerable.Empty<string>()).ToArray());
    }

    public static Plan Build(AppDatabase db, Deal deal, DateTime today)
    {
        if (deal == null)
            throw new BusinessException(App.Translations.Integrations.ApplicationCreateNeedsDeal);
        var plan = new Plan { DeliveryApp = ErpTargets.EffectiveDeliveryApp(deal) };

        var erp = ErpTargets.ForDeal(db, deal);
        if (erp != null && string.Equals(erp.Adapter, ErpTargets.AdapterFlowErp, StringComparison.OrdinalIgnoreCase))
        {
            plan.SkipReason = Texts.Format(App.Translations.Integrations.AppSoldThroughErp, ErpMapper.DealLabel(deal), erp.Label);
            return plan;
        }

        var items = db.DealItemSet.Where(i => i.Deal == deal).ToArray();
        var lines = items.Select(ErpMapper.Line).ToList();
        if (!ErpMapper.NeedsApplication(plan.DeliveryApp, lines))
        {
            plan.SkipReason = Texts.Format(App.Translations.Integrations.AppDeliversNothing, ErpMapper.DealLabel(deal), plan.DeliveryApp);
            return plan;
        }

        plan.Application = ApplicationData(db, deal, out var note);
        plan.Note = note;
        var currency = (ProductSettings.CurrencyCode(deal.Product) ?? "").Trim().ToUpperInvariant();
        var externalId = ApplicationExternalId(deal);
        foreach (var (line, e) in ErpMapper.Entitlements(lines, currency, today))
        {
            e.ApplicationExternalIds.Add(externalId);
            e.SaleId = deal.Id;
            e.OrderNumber = deal.DealNumber ?? "";
            plan.Entitlements.Add((line, e));
        }
        return plan;
    }

    public static ErpApplicationData ApplicationData(AppDatabase db, Deal deal, out string note)
    {
        var company = deal.Company ?? throw new BusinessException(Texts.Format(App.Translations.Integrations.DealHasCompanyMakejFiles, ErpMapper.DealLabel(deal)));
        var currency = (ProductSettings.CurrencyCode(deal.Product) ?? "").Trim().ToUpperInvariant();
        var companyContacts = db.ContactSet.Where(c => c.Company == company).ToList();
        var choice = ErpMapper.Contacts(deal, companyContacts);
        note = choice.Note;
        var approvalLocal = choice.Approver;
        return new ErpApplicationData
        {
            ExternalIds = new List<string> { ApplicationExternalId(deal) },
            Name = $"{ErpMapper.DealLabel(deal)} {(deal.Name ?? "").Trim()}".Trim(),
            SaleId = deal.Id,
            SaleNumber = deal.DealNumber ?? "",
            Company = ErpMapper.Company(company, approvalLocal, currency),
            CompanyExternalId = ErpExternalId.Of(ErpLedger.KindCompany, company.Id.ToString()),
            Contacts = choice.Contacts.Select(c => c.Data).ToList(),
            ApprovalContact = approvalLocal == null ? null : choice.Contacts.First(c => c.Local.Id == approvalLocal.Id).Data,
        };
    }

    public static ErpOperations.OperationResult Run(AppDatabase db, ErpTargetSpec target, IErpAdapter adapter, Deal deal, ErpOperations.Options options, DateTime today)
    {
        var apps = ErpAdapters.Require<IApplications>(adapter, target);
        var system = adapter.SystemName;
        var plan = Build(db, deal, today);
        if (plan.SkipReason != null)
            return ErpOperations.OperationResult.Skip(plan.SkipReason);

        var company = deal.Company;
        var dealKey = deal.Id.ToString();
        var appRow = ErpLedger.Find(db, system, KindApplication, dealKey);
        var appFingerprint = plan.Fingerprint();
        var sent = new List<object>();
        var created = 0;
        var updated = 0;

        if (options.Resend || appRow == null || appRow.Fingerprint != appFingerprint)
        {
            apps.UpsertApplication(plan.Application);
            if (appRow == null) created++; else updated++;
            appRow = ErpLedger.Record(db, system, KindApplication, dealKey, plan.Application.ExternalIds[0], deal, company,
                number: deal.DealNumber ?? "", fingerprint: appFingerprint, state: "ACTIVE",
                detail: $"{plan.Application.Name}; approval contact {plan.Application.ApprovalContact?.Name ?? "(none)"}");
        }

        foreach (var (line, e) in plan.Entitlements)
        {
            var row = ErpLedger.Find(db, system, KindEntitlement, line.LocalId);
            var fingerprint = e.Fingerprint();
            if (!options.Resend && row != null && row.Fingerprint == fingerprint)
                continue;
            apps.UpsertEntitlement(e);
            if (row == null) created++; else updated++;
            ErpLedger.Record(db, system, KindEntitlement, line.LocalId, e.ExternalId, deal, company, code: e.Kind, number: dealKey,
                fingerprint: fingerprint, state: "ACTIVE", detail: $"{e.Kind} {e.Name} {e.Rate:0.##} {e.Currency}{(string.IsNullOrEmpty(e.Unit) ? "" : "/" + e.Unit)}");
            sent.Add(new { externalId = e.ExternalId, kind = e.Kind, name = e.Name, rate = e.Rate, unit = e.Unit, quantity = e.Quantity, billingFrequency = e.BillingFrequency });
        }

        var where = target?.Label ?? system;
        if (created == 0 && updated == 0)
            return new ErpOperations.OperationResult
            {
                Success = true,
                AlreadyDone = true,
                Message = Texts.Format(App.Translations.Integrations.AppAlreadyThere, ErpMapper.DealLabel(deal), where, plan.Entitlements.Count),
            };

        var summary = JsonSerializer.Serialize(new
        {
            operation = ErpOperations.ApplicationCreate,
            target = system,
            application = plan.Application.ExternalIds[0],
            name = plan.Application.Name,
            deliveryApp = plan.DeliveryApp,
            approvalContact = plan.Application.ApprovalContact?.Name,
            contacts = plan.Application.Contacts.Select(c => new { name = c.Name, roles = c.Roles }).ToList(),
            entitlements = sent,
            note = plan.Note,
            createdAt = DateTime.Now.ToString("s"),
        });
        var kinds = plan.Entitlements.GroupBy(x => x.Entitlement.Kind).Select(g => $"{g.Count()} {g.Key}").ToList();
        return new ErpOperations.OperationResult
        {
            Success = true,
            Created = created,
            Message = Texts.Format(appRow != null && updated > 0 && created == 0 ? App.Translations.Integrations.AppUpdatedIn : App.Translations.Integrations.AppCreatedIn, ErpMapper.DealLabel(deal), plan.Application.Name, where)
                + (kinds.Count > 0 ? " " + Texts.Format(App.Translations.Integrations.AppWithEntitlements, string.Join(", ", kinds)) : " " + App.Translations.Integrations.AppNoEntitlement)
                + (plan.Application.ApprovalContact != null ? Texts.Format(App.Translations.Integrations.AppApprovalContact, plan.Application.ApprovalContact.Name) : App.Translations.Integrations.AppNoApprovalContact)
                + (string.IsNullOrEmpty(plan.Note) ? "" : " " + Texts.Format(App.Translations.Integrations.AppNote, plan.Note)),
            Summary = summary,
        };
    }

    public static string Preview(AppDatabase db, ErpTargetSpec target, Deal deal)
    {
        try
        {
            var plan = Build(db, deal, DateTime.Today);
            if (plan.SkipReason != null)
                return plan.SkipReason;
            var kinds = plan.Entitlements.GroupBy(x => x.Entitlement.Kind).Select(g => $"{g.Count()} {g.Key}").ToList();
            return Texts.Format(App.Translations.Integrations.AppPreviewCreate, plan.Application.Name, plan.Application.Company?.Name, target?.Label ?? "Makej")
                + (kinds.Count > 0 ? " " + Texts.Format(App.Translations.Integrations.AppWithEntitlements, string.Join(", ", kinds)) : " " + App.Translations.Integrations.AppPreviewNoEntitlements)
                + (plan.Application.ApprovalContact != null ? Texts.Format(App.Translations.Integrations.AppApprovalContact, plan.Application.ApprovalContact.Name) : App.Translations.Integrations.AppNoApprovalContact);
        }
        catch (BusinessException ex)
        {
            return Texts.Format(App.Translations.Integrations.OpCannotRun, ex.Message);
        }
    }
}

public static class ErpProjects
{
    public const string KindProject = "PROJECT";
    public const string DefaultKind = "PROTOTYPE";
    public const string StateRequested = "REQUESTED";
    public const string StateDone = "DONE";
    public const string StateCancelled = "CANCELLED";

    public const string DefaultSystem = "MAKEJ";

    public static string ExternalId(Activity activity) => "closeveo:activity:" + activity.Id;

    public static ErpProjectData Build(AppDatabase db, Activity activity, ErpOperations.Options options)
    {
        var deal = activity?.Deal ?? throw new BusinessException(App.Translations.Integrations.ProjectCreateNeedsActivityDeal);
        options ??= new ErpOperations.Options();
        var application = ErpApplications.ApplicationData(db, deal, out _);

        var erp = ErpTargets.ForDeal(db, deal);
        var viaErp = erp != null && ErpLedger.Find(db, erp.System, ErpLedger.KindSale, deal.Id.ToString()) != null;
        var sale = ErpExternalId.Of(ErpLedger.KindSale, deal.Id.ToString());
        var own = ErpApplications.ApplicationExternalId(deal);

        var brief = ApiStepRunner.IsApiStep(activity.DefaultActivity) && activity.PreviousActivity != null ? activity.PreviousActivity : activity;
        var contact = brief.Contact ?? activity.Contact ?? deal.Contact;
        var text = ActivityEvidence.PlainText(brief.Description ?? "").Trim();
        var developer = !string.IsNullOrWhiteSpace(options.Owner) ? options.Owner
            : !ReferenceEquals(brief, activity) || SendsAfterBrief(activity.DefaultActivity) ? brief.AssignedTo?.Email ?? "" : "";
        return new ErpProjectData
        {
            ExternalIds = new List<string> { ExternalId(activity), "closeveo:deal:" + deal.Id },
            ApplicationExternalIds = viaErp ? new List<string> { sale, own } : new List<string> { own, sale },
            Application = application,
            Name = string.IsNullOrWhiteSpace(brief.Name) ? $"Prototype for {ErpMapper.DealLabel(deal)}" : brief.Name.Trim(),
            Description = text.Length > 4000 ? text.Substring(0, 4000) + "..." : text,
            Kind = string.IsNullOrWhiteSpace(options.Kind) ? DefaultKind : options.Kind,
            Billable = options.Billable,
            Hours = options.Hours,
            ContactName = contact == null ? "" : ErpMapper.FullName(contact),
            ContactEmail = contact?.Email ?? "",
            Owner = developer,
            RequestedBy = deal.Owner?.Email ?? activity.AssignedTo?.Email ?? "",
            DealNumber = deal.DealNumber ?? "",
        };
    }

    public static ErpOperations.OperationResult Run(AppDatabase db, ErpTargetSpec target, IErpAdapter adapter, Activity activity, ErpOperations.Options options)
    {
        var projects = ErpAdapters.Require<IProjects>(adapter, target);
        var system = adapter.SystemName;
        var deal = activity.Deal;
        var key = activity.Id.ToString();
        var where = target?.Label ?? system;
        var row = ErpLedger.Find(db, system, KindProject, key);
        if (row != null && !options.Resend)
            return new ErpOperations.OperationResult
            {
                Success = true,
                AlreadyDone = true,
                Message = Texts.Format(App.Translations.Integrations.ProjAlreadyThere, activity.Name, where, row.State),
            };

        var data = Build(db, activity, options);
        var answer = projects.CreateProject(data);
        ErpLedger.Record(db, system, KindProject, key, data.ExternalIds[0], deal, deal.Company, code: data.Kind, number: deal.DealNumber ?? "",
            state: row?.State == StateDone || row?.State == StateCancelled ? row.State : StateRequested,
            detail: $"{data.Kind} '{data.Name}', {data.Hours:0.##} h, {(data.Billable ? "billable" : "not billable")}");

        var summary = JsonSerializer.Serialize(new
        {
            operation = ErpOperations.ProjectCreate,
            target = system,
            project = data.ExternalIds[0],
            applications = data.ApplicationExternalIds,
            name = data.Name,
            kind = data.Kind,
            billable = data.Billable,
            hours = data.Hours,
            owner = data.Owner,
            contact = data.ContactEmail,
            answer = answer != null && answer.Length > 1000 ? answer.Substring(0, 1000) : answer,
            createdAt = DateTime.Now.ToString("s"),
        });
        return new ErpOperations.OperationResult
        {
            Success = true,
            Created = 1,
            Message = Texts.Format(App.Translations.Integrations.ProjAskedFor, data.Name, data.Kind, $"{data.Hours:0.##}", data.Billable ? App.Translations.Integrations.ProjBillable : App.Translations.Integrations.ProjNotBillable, where)
                + " " + (options.CloseOnResolved ? App.Translations.Integrations.ProjClosesWhenResolved : App.Translations.Integrations.ProjFollowUpWhenDone),
            Summary = summary,
        };
    }

    public static bool SendsAfterBrief(DefaultActivity da)
    {
        if (da == null || !StepRunner.IsPlainActivity(da) || string.IsNullOrWhiteSpace(da.ApiUrl))
            return false;
        var parsed = ApiStepRunner.Parse(da.ApiUrl);
        return parsed != null && parsed.Value.Operation == ErpOperations.ProjectCreate;
    }

    public static void QueueAfterBrief(AppDatabase db, Activity activity)
    {
        if (activity == null || !SendsAfterBrief(activity.DefaultActivity) || activity.Deal == null
            || ActivityUtils.IsCancelled(activity) || ActivityStatus.IsFinished(activity.ActivityState))
            return;
        var key = activity.Id.ToString();
        if (db.ErpLinkSet.Any(x => x.Kind == KindProject && x.LocalId == key))
            return;
        EngineQueue.Enqueue(db, EngineQueue.KindCommand, EngineQueue.CmdProjectAfterBrief, activity);
        App.Log.Info($"ErpProjects: the brief of '{activity.Name}' is written - project.create queued.");
    }

    public static FlowErpExporter.QueueResult SendFromQueue(AppDatabase db, Activity activity)
    {
        if (activity == null)
            return new FlowErpExporter.QueueResult { Message = App.Translations.Integrations.ProjActivityGone };
        using var language = Texts.For(activity.Tenant ?? activity.Deal?.Tenant);
        var da = activity.DefaultActivity;
        if (!SendsAfterBrief(da))
            return new FlowErpExporter.QueueResult { Success = true, Message = Texts.Format(App.Translations.Integrations.ProjNoLongerAsks, activity.Name) };
        if (ActivityUtils.IsCancelled(activity))
            return new FlowErpExporter.QueueResult { Success = true, Message = Texts.Format(App.Translations.Integrations.ProjCancelledNothingSent, activity.Name) };

        ErpOperations.OperationResult result;
        try
        {
            var deal = activity.Deal ?? throw new BusinessException(App.Translations.Integrations.ProjectCreateNeedsActivityDeal);
            var code = ApiStepRunner.Parse(da.ApiUrl).Value.Target;
            var target = ErpTargets.Resolve(db, code, deal)
                ?? throw new BusinessException(App.Translations.Integrations.TaskAsksMakejProjectBut);
            result = ErpOperations.Execute(db, target, ErpOperations.ProjectCreate, activity, ErpOperations.Options.Parse(da.ApiPayload), null);
        }
        catch (BusinessException ex)
        {
            result = new ErpOperations.OperationResult { Success = false, Message = ex.Message };
        }

        if (result.RetryLater)
        {
            activity.ErrorMessage = result.Message + " " + App.Translations.Engine.EngineRetries;
            db.SaveChangesWithoutEventPropagation();
            return new FlowErpExporter.QueueResult { RetryLater = true, Message = result.Message };
        }
        if (!result.Success)
        {

            activity.ErrorMessage = result.Message;
            db.SaveChangesWithoutEventPropagation();
            return new FlowErpExporter.QueueResult { Message = result.Message };
        }

        activity.ErrorMessage = result.AlreadyDone ? $"{ActivityStatus.NoticeMarker} {result.Message}" : "";
        if (!result.AlreadyDone)
            activity.ActivitySummary = $"<p>{System.Net.WebUtility.HtmlEncode(result.Message)}</p>";
        db.SaveChangesWithoutEventPropagation();
        return new FlowErpExporter.QueueResult { Success = true, Message = result.Message };
    }

    public static string Preview(AppDatabase db, ErpTargetSpec target, Activity activity, ErpOperations.Options options)
    {
        try
        {
            var system = target?.System ?? DefaultSystem;
            var row = ErpLedger.Find(db, system, KindProject, activity.Id.ToString());
            if (row != null && !(options?.Resend ?? false))
                return Texts.Format(App.Translations.Integrations.ProjPreviewAlready, target?.Label ?? "Makej", row.State);
            var data = Build(db, activity, options);
            return Texts.Format(App.Translations.Integrations.ProjPreviewAsk, target?.Label ?? "Makej", data.Name, data.Kind, $"{data.Hours:0.##}", data.Billable ? App.Translations.Integrations.ProjBillable : App.Translations.Integrations.ProjNotBillable, data.Application?.Company?.Name)
                + (string.IsNullOrEmpty(data.ContactEmail) ? App.Translations.Integrations.ProjWithoutContact : Texts.Format(App.Translations.Integrations.ProjContact, data.ContactName, data.ContactEmail))
                + (string.IsNullOrEmpty(data.Owner) ? App.Translations.Integrations.ProjMakejAssigns : Texts.Format(App.Translations.Integrations.ProjDeveloper, data.Owner));
        }
        catch (BusinessException ex)
        {
            return Texts.Format(App.Translations.Integrations.OpCannotRun, ex.Message);
        }
    }

    public sealed class Resolution
    {
        public string ExternalId = "";
        public string Status = "";
        public string DemoUrl = "";
        public decimal? Hours;
        public string Note = "";
    }

    public static Resolution Parse(string body)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new BusinessException(App.Translations.Integrations.ProjResolvedNotObject);
        string Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
        var r = new Resolution { ExternalId = Text("externalId"), Status = Text("status").ToUpperInvariant(), DemoUrl = Text("demoUrl"), Note = Text("note") };
        if (r.ExternalId.Length == 0 && root.TryGetProperty("externalIds", out var ids) && ids.ValueKind == JsonValueKind.Array)
            r.ExternalId = ids.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "")
                .FirstOrDefault(x => x.StartsWith("closeveo:activity:", StringComparison.Ordinal)) ?? "";
        foreach (var name in new[] { "actualHours", "hours" })
            if (!r.Hours.HasValue && root.TryGetProperty(name, out var h) && h.ValueKind == JsonValueKind.Number && h.TryGetDecimal(out var hours))
                r.Hours = hours;
        return r;
    }

    public static string NormalizeStatus(string status)
    {
        switch ((status ?? "").Trim().ToUpperInvariant())
        {
            case "DONE": case "RESOLVED": case "COMPLETED": return StateDone;
            case "CANCELLED": case "CANCELED": case "REJECTED": return StateCancelled;
            default: return null;
        }
    }

    public static FlowErpExporter.ManualExportResult HandleResolved(AppDatabase db, string body, Jetveo.Runtime.Api.Data.IBusinessContext ctx)
    {
        var caller = (ctx?.User?.Payload as TenantPayload)?.TenantId;
        using var language = Texts.For(caller.HasValue ? db.TenantSet.FirstOrDefault(t => t.Id == caller.Value) : null);
        FlowErpExporter.ManualExportResult result;
        string externalId = "", reference = "project";
        try
        {
            var r = Parse(body);
            externalId = r.ExternalId;
            result = Resolve(db, r, caller, out reference);
        }
        catch (JsonException ex)
        {
            result = new FlowErpExporter.ManualExportResult { Success = false, Message = Texts.Format(App.Translations.Integrations.ProjResolvedNotJson, ex.Message) };
        }
        catch (BusinessException ex)
        {
            result = new FlowErpExporter.ManualExportResult { Success = false, Message = ex.Message };
        }
        catch (Exception ex)
        {
            App.Log.Error("ErpProjects: project.resolved failed", ex);
            result = new FlowErpExporter.ManualExportResult { Success = false, Message = $"{ex.GetType().Name}: {ex.Message}" };
        }
        FlowErpExporter.WritePushHistory(db, "Makej", "project.resolved", externalId, reference, body, result, 0);
        App.Log.Info($"ErpProjects: project.resolved {externalId}: {result.Message}");
        return result;
    }

    public static FlowErpExporter.ManualExportResult Resolve(AppDatabase db, Resolution r, Guid? callerTenant, out string reference)
    {
        reference = "project";
        const string prefix = "closeveo:activity:";
        if (!r.ExternalId.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParse(r.ExternalId.Substring(prefix.Length), out var id))
            throw new BusinessException(Texts.Format(App.Translations.Integrations.ProjResolvedNoActivity, r.ExternalId, prefix));
        var state = NormalizeStatus(r.Status) ?? throw new BusinessException(Texts.Format(App.Translations.Integrations.ProjResolvedUnknownStatus, r.Status));
        var source = db.ActivitySet.FirstOrDefault(a => a.Id == id) ?? throw new BusinessException(Texts.Format(App.Translations.Integrations.ProjResolvedNoSuchActivity, id));
        var deal = source.Deal ?? throw new BusinessException(Texts.Format(App.Translations.Integrations.ProjResolvedNoDeal, source.Name));
        reference = string.IsNullOrWhiteSpace(deal.DealNumber) ? reference : deal.DealNumber;
        using var language = Texts.For(deal.Tenant ?? source.Tenant);
        if (callerTenant == null || deal.Tenant?.Id != callerTenant.Value)
            throw new BusinessException(App.Translations.Integrations.ProjResolvedOtherTenant);

        var key = id.ToString();
        var row = db.ErpLinkSet.FirstOrDefault(x => x.Kind == KindProject && x.LocalId == key);
        if (row != null && row.State == state)
            return new FlowErpExporter.ManualExportResult { Success = true, Message = Texts.Format(App.Translations.Integrations.ProjResolvedAlready, source.Name, state) };

        var hours = r.Hours.HasValue ? $"{r.Hours.Value:0.##} h" : "";
        var link = string.IsNullOrWhiteSpace(r.DemoUrl) ? "<p>" + System.Net.WebUtility.HtmlEncode(App.Translations.Integrations.ProjDoneNoDemo) + "</p>"
            : "<p>" + System.Net.WebUtility.HtmlEncode(App.Translations.Integrations.ProjPrototypeReady) + $" <a href=\"{System.Net.WebUtility.HtmlEncode(r.DemoUrl)}\" target=\"_blank\">{System.Net.WebUtility.HtmlEncode(r.DemoUrl)}</a></p>";
        var details = (hours.Length > 0 ? "<p>" + System.Net.WebUtility.HtmlEncode(Texts.Format(App.Translations.Integrations.ProjHoursSpent, hours)) + "</p>" : "")
            + (r.Note.Length > 0 ? $"<p>{System.Net.WebUtility.HtmlEncode(r.Note)}</p>" : "");
        var ledgerDetail = string.Join("; ", new[] { r.DemoUrl, hours, r.Note }.Where(s => !string.IsNullOrWhiteSpace(s)));

        if (Options(source).CloseOnResolved)
        {
            source.ActivitySummary = (state == StateDone ? link : "<p>" + System.Net.WebUtility.HtmlEncode(App.Translations.Integrations.ProjMakejCancelled) + "</p>") + details;
            source.ErrorMessage = "";
            source.WaitingForPreviousActivity = false;
            var closed = source.ActivityState == ActivityState.CLOSE || source.CanChangeState(ActivityState.CLOSE);
            if (closed)
                source.ActivityState = ActivityState.CLOSE;
            db.SaveChanges();
            ErpLedger.Record(db, row?.ErpSystem ?? DefaultSystem, KindProject, key, r.ExternalId, deal, deal.Company, number: deal.DealNumber ?? "", state: state,
                detail: ledgerDetail);
            if (!closed)
                App.Log.Warning($"ErpProjects: '{source.Name}' cannot move from {source.ActivityState?.Code} to CLOSE - the outcome is in its summary, the state stays.");
            return new FlowErpExporter.ManualExportResult
            {
                Success = true,
                Message = Texts.Format(state == StateDone
                        ? (closed ? App.Translations.Integrations.ProjDoneClosed : App.Translations.Integrations.ProjDoneKept)
                        : (closed ? App.Translations.Integrations.ProjCancelledClosed : App.Translations.Integrations.ProjCancelledKept), source.Name)
                    + (state == StateDone && !string.IsNullOrWhiteSpace(r.DemoUrl) ? " " + App.Translations.Integrations.ProjWithDemoLink : "") + ".",
            };
        }

        Activity created;
        if (state == StateDone)
        {

            var doneTemplate = Options(source).DoneTemplate;
            var template = string.IsNullOrWhiteSpace(doneTemplate) ? null
                : db.DefaultActivitySet.FirstOrDefault(d => d.Name == doneTemplate && !d.Archived);
            created = template != null
                ? ActivityChain.AddFollowUpActivity(db, source, template, deal, template.Name)
                : db.ActivitySet.Add(new Activity
                {
                    Name = Texts.Format(App.Translations.Integrations.ProjPrototypeReadyName, source.Name),
                    Type = ActivityType.Task,
                    ActivityState = ActivityState.NEW,
                    StepVisibility = StepVisibility.BUSINESS,
                    AssignedTo = source.AssignedTo,
                    PlannedTo = DateTime.Now,
                    Deal = deal,
                    Contact = source.Contact ?? deal.Contact,
                    PreviousActivity = source,
                    DealStage = deal.DealStage,
                });
            created.Description = link + details + (created.Description ?? "");
        }
        else
        {
            created = db.ActivitySet.Add(new Activity
            {
                Name = Texts.Format(App.Translations.Integrations.ProjPrototypeCancelledName, source.Name),
                Type = ActivityType.Note,
                ActivityState = ActivityState.NEW,
                StepVisibility = StepVisibility.BUSINESS,
                AssignedTo = source.AssignedTo,
                PlannedTo = DateTime.Now,
                Deal = deal,
                Contact = source.Contact ?? deal.Contact,
                PreviousActivity = source,
                DealStage = deal.DealStage,
                Description = "<p>" + System.Net.WebUtility.HtmlEncode(App.Translations.Integrations.ProjMakejCancelled) + "</p>" + (r.Note.Length > 0 ? $"<p>{System.Net.WebUtility.HtmlEncode(r.Note)}</p>" : ""),
            });
        }
        ProductFamilyUtils.SeedFromDeal(db, created);
        db.SaveChanges();

        ErpLedger.Record(db, row?.ErpSystem ?? DefaultSystem, KindProject, key, r.ExternalId, deal, deal.Company, number: deal.DealNumber ?? "", state: state,
            detail: ledgerDetail);
        return new FlowErpExporter.ManualExportResult
        {
            Success = true,
            Message = state == StateDone
                ? Texts.Format(App.Translations.Integrations.ProjDoneFollowUp, source.Name, created.Name, created.AssignedTo?.Name ?? App.Translations.Integrations.ProjTheDeal) + (string.IsNullOrWhiteSpace(r.DemoUrl) ? "" : " " + App.Translations.Integrations.ProjWithDemoLink) + "."
                : Texts.Format(App.Translations.Integrations.ProjCancelledNote, source.Name),
        };
    }

    private static ErpOperations.Options Options(Activity source)
    {
        try { return ErpOperations.Options.Parse(source.DefaultActivity?.ApiPayload); }
        catch (BusinessException) { return new ErpOperations.Options(); }
    }
}
