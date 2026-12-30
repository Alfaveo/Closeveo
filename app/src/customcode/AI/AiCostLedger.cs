namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

public static class AiCostLedger
{
    private sealed class Frame
    {
        public Guid? ActivityId;
        public Guid? DealId;

        public Guid? TenantId;
        public string Label;
        public Frame Parent;
    }

    public static Guid? CurrentTenantId => Current.Value?.TenantId;

    private static readonly AsyncLocal<Frame> Current = new AsyncLocal<Frame>();

    private sealed class Popper : IDisposable
    {
        private readonly Frame frame;
        public Popper(Frame frame) { this.frame = frame; }
        public void Dispose()
        {
            if (Current.Value == frame)
                Current.Value = frame.Parent;
        }
    }

    public static IDisposable For(Activity activity = null, Deal deal = null, string label = null)
    {
        var parent = Current.Value;
        var frame = new Frame
        {
            ActivityId = activity?.Id ?? parent?.ActivityId,
            DealId = deal?.Id ?? parent?.DealId,
            TenantId = SafeId(() => (activity?.Deal?.Tenant ?? activity?.Tenant ?? deal?.Tenant)?.Id) ?? parent?.TenantId,
            Label = !string.IsNullOrWhiteSpace(label) ? label : parent?.Label,
            Parent = parent,
        };
        Current.Value = frame;
        return new Popper(frame);
    }

    public static IDisposable Label(string label) => For(label: label);

    internal static Action<AiUsage> RecordOverride = null;

    internal static void Record(AppDatabase db, AiService.CallStats stats, bool failed, string context, EngineRun run)
    {
        if (stats == null)
            return;
        Book(db, stats.Model, stats.Provider, stats.InputTokens, stats.OutputTokens, stats.ReasoningTokens,
            stats.Cost, failed, stats.ElapsedMs, stats.GatewayCallId, context, run);
    }

    private static void Book(AppDatabase db, string model, string provider, int? input, int? output, int? reasoning,
        decimal? cost, bool failed, long elapsedMs, string callId, string context, EngineRun run)
    {
        if (db == null && RecordOverride == null)
            return;
        try
        {
            var frame = Current.Value;

            Activity activity = null;
            var activityId = SafeId(() => run?.Activity?.Id) ?? frame?.ActivityId;
            if (activityId.HasValue && db != null)
                activity = db.ActivitySet.FirstOrDefault(a => a.Id == activityId.Value);

            var document = run?.Document;
            Deal deal = activity?.Deal ?? document?.Deal;
            if (deal == null && frame?.DealId != null && db != null)
                deal = db.DealSet.FirstOrDefault(d => d.Id == frame.DealId.Value);

            var product = document?.Product ?? deal?.Product ?? ProductFamilyUtils.CurrentProduct(activity) ?? deal?.InquirySource?.Product;
            var user = activity?.AssignedTo ?? document?.Owner ?? deal?.Owner;

            var row = new AiUsage
            {
                Model = Cut(model, 200),
                Provider = Cut(provider, 60),
                Source = Cut(!string.IsNullOrWhiteSpace(frame?.Label) ? frame.Label : context, 300),
                Operation = Cut(run == null ? "" : $"{run.Kind}/{run.Name}", 200),

                ActivityType = activity?.Type?.Code ?? (document != null ? ActivityType.Document.Code : ""),
                InputTokens = input ?? 0,
                OutputTokens = output ?? 0,
                ReasoningTokens = reasoning ?? 0,
                CostUsd = cost ?? 0m,
                CostKnown = cost.HasValue,
                Failed = failed,
                DurationMs = elapsedMs,
                GatewayCallId = Cut(callId, 200),
            };

            if (RecordOverride != null)
            {
                row.Activity = activity;
                row.Deal = deal;
                RecordOverride(row);
                return;
            }

            row = db.AiUsageSet.Add(row);

            Link(() => { if (activity != null) row.Activity = activity; });
            Link(() => { if (document != null) row.Document = document; });
            Link(() => { if (activity?.DefaultActivity != null) row.DefaultActivity = activity.DefaultActivity; });
            Link(() => { if (deal != null) row.Deal = deal; });
            Link(() => { if (product != null) row.Product = product; });
            Link(() => { if (user != null) row.AppUser = user; });

            Link(() =>
            {
                var tenant = deal?.Tenant ?? activity?.Tenant ?? document?.Tenant;
                var tenantId = tenant?.Id ?? frame?.TenantId ?? TenantConfig.AmbientTenantId();
                if (tenant == null && tenantId != null) tenant = db.TenantSet.FirstOrDefault(t => t.Id == tenantId.Value);
                if (tenant != null) row.Tenant = tenant;
            });
        }
        catch (Exception ex)
        {
            App.Log.Debug($"AiCostLedger: the call of {model} could not be booked ({ex.Message}).");
        }
    }

    private static void Link(Action set)
    {
        try { set(); }
        catch (Exception ex) { App.Log.Debug($"AiCostLedger: a link of the usage row was not set ({ex.Message})."); }
    }

    private static Guid? SafeId(Func<Guid?> read)
    {
        try { return read(); }
        catch (Exception) { return null; }
    }

    private static string Cut(string s, int max)
    {
        s ??= "";
        return s.Length <= max ? s : s.Substring(0, max);
    }
}
