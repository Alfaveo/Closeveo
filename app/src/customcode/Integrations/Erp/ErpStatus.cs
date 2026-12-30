namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class ErpStatus
{
    public const int ProblemDays = 7;

    public sealed class Problem
    {
        public string What = "";
        public string Detail = "";
        public string Link = "";
        public DateTime? At;
    }

    public sealed class TargetSnapshot
    {
        public string Code = "";
        public string Label = "";
        public string Adapter = "";
        public string Capabilities = "";
        public bool Enabled;
        public bool Configured;
        public string Url = "";
        public bool AutoExport;
        public bool Polling;
        public DateTime? LastExportAt;
        public DateTime? LastPushAt;
        public string LastPush = "";
        public bool LastPushOk = true;
        public DateTime? LastReadAt;
        public int Companies;
        public int OpenOrders;
        public int ActiveSubscriptions;
        public int PriceLists;
        public int Invoices;
        public int ActivePlans;
        public List<Problem> Problems = new List<Problem>();
    }

    public sealed class Snapshot
    {

        public bool Configured;
        public string Url = "";
        public bool AutoExport;
        public bool Polling;
        public DateTime? LastExportAt;
        public DateTime? LastPushAt;
        public string LastPush = "";
        public bool LastPushOk = true;
        public DateTime? LastReadAt;
        public int Companies;
        public int OpenOrders;
        public int ActiveSubscriptions;
        public int PriceLists;
        public int QueuedExports;
        public List<TargetSnapshot> Targets = new List<TargetSnapshot>();
        public List<Problem> Problems = new List<Problem>();
    }

    public static Snapshot Compute(AppDatabase db, DateTime now)
    {
        var snapshot = new Snapshot();
        var from = now.AddDays(-ProblemDays);
        var targets = ErpTargets.All(db);
        snapshot.Configured = targets.Count > 0;

        foreach (var target in targets)
        {
            var t = new TargetSnapshot
            {
                Code = target.Code,
                Label = target.Label,
                Adapter = target.Adapter,
                Capabilities = ErpAdapters.DescribeCapabilities(target.Capabilities),
                Enabled = target.Enabled,
                Configured = target.IsConfigured,
                Url = target.Url,
                AutoExport = target.AutoExportOnWon,
                Polling = target.SyncFromErp,
            };
            var ledger = db.ErpLinkSet.Where(l => l.ErpSystem == target.Code).ToList();
            t.Companies = ledger.Count(l => l.Kind == ErpLedger.KindCompany);
            t.OpenOrders = ledger.Count(l => l.Kind == ErpLedger.KindOrder && !ErpOrderStatus.IsFinal(l.State));
            t.ActiveSubscriptions = ledger.Count(l => l.Kind == ErpLedger.KindSubscription && l.State == ErpPull.SubscriptionActive);
            t.PriceLists = ledger.Count(l => l.Kind == ErpLedger.KindPriceList);
            t.Invoices = ledger.Count(l => l.Kind == ErpLedger.KindInvoice);
            t.ActivePlans = ledger.Count(l => l.Kind == ErpInvoicing.KindRecurring && l.State == ErpInvoicing.PlanActive);
            t.LastReadAt = ledger.Where(l => l.Kind == ErpLedger.KindCursor).Select(l => l.SyncedAt).FirstOrDefault();

            var calls = db.WebhookHistorySet.Where(w => w.Source == target.Code && w.ReceivedAt >= from).ToList();
            t.LastExportAt = calls.Where(c => (c.EventType == "order.create" || c.EventType == "offer.create" || c.EventType == "invoice.create") && c.State == "OK")
                .Select(c => (DateTime?)c.ReceivedAt).OrderByDescending(x => x).FirstOrDefault();
            var push = calls.Where(c => (c.EventType ?? "").StartsWith("push.", StringComparison.Ordinal)).OrderByDescending(c => c.ReceivedAt).FirstOrDefault();
            if (push != null)
            {
                t.LastPushAt = push.ReceivedAt;
                t.LastPush = Short($"{push.EventType.Substring(5)}: {push.Name}");
                t.LastPushOk = push.State == "OK";
            }
            var reads = calls.Where(c => c.EventType == "changes.read" && c.State == "OK").Select(c => (DateTime?)c.ReceivedAt).OrderByDescending(x => x).FirstOrDefault();
            if (reads.HasValue && (!t.LastReadAt.HasValue || reads > t.LastReadAt))
                t.LastReadAt = reads;

            foreach (var call in calls.Where(c => c.State != "OK").OrderByDescending(c => c.ReceivedAt).Take(10))
                t.Problems.Add(new Problem { What = Texts.Format(App.Translations.Integrations.StatusCallFailed, target.Code, call.EventType), Detail = Reason(call), At = call.ReceivedAt });
            foreach (var row in ledger.Where(l => !string.IsNullOrEmpty(l.LastError)).OrderByDescending(l => l.SyncedAt).Take(5))
                t.Problems.Add(new Problem { What = Texts.Format(App.Translations.Integrations.StatusNotUpdated, target.Code, row.Kind, row.Code), Detail = row.LastError, At = row.SyncedAt });
            if (target.Enabled && !target.IsConfigured)
                t.Problems.Add(new Problem { What = Texts.Format(App.Translations.Integrations.StatusNotConfigured, target.Code), Detail = App.Translations.Integrations.StatusUrlKeyMissing, At = now });

            t.Problems = t.Problems.OrderByDescending(p => p.At ?? DateTime.MinValue).ToList();
            snapshot.Targets.Add(t);
            snapshot.Companies += t.Companies;
            snapshot.OpenOrders += t.OpenOrders;
            snapshot.ActiveSubscriptions += t.ActiveSubscriptions;
            snapshot.PriceLists += t.PriceLists;
            snapshot.AutoExport |= t.AutoExport;
            snapshot.Polling |= t.Polling;
            snapshot.LastExportAt = Latest(snapshot.LastExportAt, t.LastExportAt);
            snapshot.LastReadAt = Latest(snapshot.LastReadAt, t.LastReadAt);
            if (t.LastPushAt.HasValue && (!snapshot.LastPushAt.HasValue || t.LastPushAt > snapshot.LastPushAt))
            {
                snapshot.LastPushAt = t.LastPushAt;
                snapshot.LastPush = t.LastPush;
                snapshot.LastPushOk = t.LastPushOk;
            }
            snapshot.Problems.AddRange(t.Problems);
        }
        snapshot.Url = string.Join(", ", snapshot.Targets.Where(t => t.Enabled).Select(t => $"{t.Code} {t.Url}".Trim()));

        var audits = db.ActivitySet
            .Where(a => a.ErrorMessage != "" && a.Deal != null && a.Type == ActivityType.API
                && !a.ErrorMessage.StartsWith(ActivityStatus.NoticeMarker)
                && (a.Name == FlowErpExporter.ExportActivityName || a.Name == "Export to FlowERP"
                    || (a.DefaultActivity != null && a.DefaultActivity.StepOperation == StepOperation.API_CALL)))
            .Select(a => new { a.Name, a.ErrorMessage, a.ChangedAt, a.DateCreated, DealId = a.Deal.Id, a.Deal.DealNumber, DealName = a.Deal.Name })
            .ToList()
            .OrderByDescending(a => a.ChangedAt ?? a.DateCreated).Take(10);
        foreach (var audit in audits)
            snapshot.Problems.Add(new Problem
            {
                What = Texts.Format(App.Translations.Integrations.StatusDealAudit, audit.DealNumber, audit.DealName, audit.Name),
                Detail = audit.ErrorMessage,
                Link = App.Urls.Pages.Deal_detail.Generate(audit.DealId),
                At = audit.ChangedAt ?? audit.DateCreated,
            });

        var runs = db.EngineRunSet.Where(r => r.Name == EngineQueue.CmdErpExport || r.Name == "API_CALL" || r.Name == EngineQueue.CmdProjectAfterBrief).ToList();
        snapshot.QueuedExports = runs.Count(r => r.State == EngineQueue.Queued || r.State == EngineQueue.Running);
        foreach (var run in runs.Where(r => r.State == EngineQueue.Failed && r.FinishedAt >= from).OrderByDescending(r => r.FinishedAt).Take(5))
            snapshot.Problems.Add(new Problem
            {
                What = run.Name == "API_CALL" ? App.Translations.Integrations.StatusApiStepGaveUp : run.Name == EngineQueue.CmdProjectAfterBrief ? App.Translations.Integrations.StatusProjectRefused : App.Translations.Integrations.StatusExportGaveUp,
                Detail = run.Error ?? run.Reason ?? "",
                At = run.FinishedAt,
            });

        var notes = db.ActivitySet
            .Where(a => a.ActivityState == ActivityState.NEW && a.Type == ActivityType.Note && a.Deal != null
                && (a.Name.StartsWith("FlowERP: ") || a.Name.StartsWith("ERP: ") || a.Name.Contains(": offer ") || a.Name.Contains(": order ")
                    || a.Name.Contains(": nabídka ") || a.Name.Contains(": objednávka ")))
            .OrderByDescending(a => a.DateCreated).Take(10)
            .Select(a => new { a.Name, a.DateCreated, DealId = a.Deal.Id, a.Deal.DealNumber })
            .ToList();
        foreach (var note in notes)
            snapshot.Problems.Add(new Problem
            {
                What = Texts.Format(App.Translations.Integrations.StatusDealNote, note.DealNumber, note.Name),
                Detail = App.Translations.Integrations.StatusOpenNote,
                Link = App.Urls.Pages.Deal_detail.Generate(note.DealId),
                At = note.DateCreated,
            });

        snapshot.Problems = snapshot.Problems.OrderByDescending(p => p.At ?? DateTime.MinValue).ToList();
        return snapshot;
    }

    private static DateTime? Latest(DateTime? a, DateTime? b) => !a.HasValue ? b : !b.HasValue ? a : a > b ? a : b;

    private static string Reason(WebhookHistory call)
    {
        var prefix = WebhookLog.Error("");
        var state = call.State ?? "";
        var message = state.StartsWith(prefix, StringComparison.Ordinal) ? state.Substring(prefix.Length) : state;
        var name = (call.Name ?? "").Trim();
        if (name.Length == 0 || message.StartsWith(name, StringComparison.Ordinal))
            return message;
        return message.Length == 0 ? name : $"{name}: {message}";
    }

    private static string Short(string text) => text.Length <= 90 ? text : text.Substring(0, 87).TrimEnd() + "...";
}
