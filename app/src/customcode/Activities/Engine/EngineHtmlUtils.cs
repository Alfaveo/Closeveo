namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

public static class EngineHtmlUtils
{
    private static string E(string s) => Html.E(s);

    private static string Note(string text, string tone) => $"<div class=\"en-note {tone}\">{E(text)}</div>";

    public static string Schedule(EngineViewUtils.Model m)
    {
        var t = App.Translations.EnginePage;
        var sb = new StringBuilder();
        foreach (var s in m.Schedule)
        {
            var meta = new List<string>();
            if (s.NextRun.HasValue) meta.Add(E(Texts.Format(t.NextRun, $"{s.NextRun.Value:HH:mm}")));
            var last = s.Last;
            if (last != null)
            {
                var outcome = last.State == EngineQueue.Failed ? $"<b class=\"en-red\">{E(t.Failed)}</b>"
                            : last.State == EngineQueue.Running ? $"<b class=\"en-blue\">{E(t.Running)}</b>" : "ok";
                meta.Add(E(Texts.Format(t.LastRun, $"{last.StartedAt ?? last.RunAt:d.M. HH:mm}")) + " " + outcome
                    + (last.DurationMs > 0 ? " " + EngineGrid.Duration(last.DurationMs) : ""));
            }
            sb.Append($"<div class=\"en-row\"><b class=\"en-name\">{E(s.Name)}</b><span class=\"en-main\">{E(s.Cadence)}</span><span class=\"en-meta\">{string.Join(" &middot; ", meta)}</span>");

            var warn = !string.IsNullOrWhiteSpace(s.Warning);
            var note = warn ? s.Warning : !string.IsNullOrWhiteSpace(last?.Error) ? last.Error : last?.Reason;
            if (!string.IsNullOrWhiteSpace(note)) sb.Append(Note(EngineGrid.Shorten(note, 220), warn ? "en-amb" : "en-mut"));
            sb.Append("</div>");
        }
        return sb.ToString();
    }

    public static string Integrations(EngineViewUtils.Model m)
    {
        var sb = new StringBuilder("<table>");
        foreach (var r in m.Integrations)
            sb.Append($"<tr><td>{E(r.Name)}</td><td><span class=\"en-pill {(r.Level == "error" ? "en-red" : r.Level == "warn" ? "en-amb" : "en-ok")}\">{E(r.State)}</span></td><td class=\"en-mut\">{E(r.Detail)}</td></tr>");
        return sb.Append("</table>").ToString();
    }

    public static string Erp(ErpStatus.Snapshot s)
    {
        if (s == null)
            return "";
        var t = App.Translations.EnginePage;
        if (!s.Configured)
            return $"<b class=\"en-red\">{E(t.ErpNoTarget)}</b>";

        string When(DateTime? at) => at.HasValue ? EngineGrid.Time(at) : t.Never;
        var sb = new StringBuilder();
        foreach (var x in s.Targets)
        {
            var back = x.Polling ? t.BackPolling : x.Adapter == ErpTargets.AdapterFaktApp ? t.BackInvoiceWebhook : x.Adapter == ErpTargets.AdapterFlowErp ? t.BackSendToCloseveo : t.BackPush;
            sb.Append($"<div class=\"en-target {(!x.Enabled ? "en-mut" : x.Configured ? "en-ok" : "en-red")}\"><div class=\"en-ink\">");
            sb.Append($"<div><b>{E(x.Label)}</b>{(x.Enabled ? "" : $" <span class=\"en-mut\">({E(t.Disabled)})</span>")} &middot; {E(x.Url)}</div>");
            sb.Append($"<div class=\"en-mut\">{E(Texts.Format(t.Can, x.Capabilities))}</div>");
            sb.Append($"<div>{E(t.AutoExport)} <b>{E(x.AutoExport ? t.On : t.Off)}</b> &middot; {E(Texts.Format(t.ChangesFrom, x.Code))} <b>{E(back)}</b></div>");
            sb.Append($"<div>{E(Texts.Format(t.LastMoves, When(x.LastExportAt), x.Code, When(x.LastReadAt), When(x.LastPushAt)))}"
                + (x.LastPushAt.HasValue ? $" <span class=\"{(x.LastPushOk ? "en-ok" : "en-red")}\">({E(x.LastPush)})</span>" : "") + "</div>");
            sb.Append($"<div class=\"en-mut\">{E(Texts.Format(t.TargetCounts, x.Companies, x.OpenOrders, x.ActiveSubscriptions, x.PriceLists, x.Invoices, x.ActivePlans))}</div></div></div>");
        }
        sb.Append($"<div class=\"en-mut\">{E(Texts.Format(t.QueuedExports, s.QueuedExports))}</div>");
        if (s.Problems.Count == 0)
            return sb.Append($"<div class=\"en-ok\">{E(t.NothingNeedsPerson)}</div>").ToString();

        sb.Append("<table>");
        foreach (var p in s.Problems)
            sb.Append($"<tr><td class=\"en-mut\">{E(When(p.At))}</td><td>{(string.IsNullOrEmpty(p.Link) ? E(p.What) : $"<a href=\"{E(p.Link)}\">{E(p.What)}</a>")}</td><td class=\"en-red\">{E(p.Detail)}</td></tr>");
        return sb.Append("</table>").ToString();
    }

    public const string Css = @"
.en-row{display:flex;flex-wrap:wrap;align-items:baseline;gap:2px 12px;padding:7px 0;border-bottom:1px solid var(--jv-component-layout-borderColor)}
.en-name{flex:0 0 200px}
.en-main{flex:1 1 240px;color:var(--jv-surface-primary-secondaryText)}
.en-meta{color:var(--jv-surface-primary-secondaryText);font-variant-numeric:tabular-nums}
.en-note{flex:1 1 100%;font-size:12px}
.en-pill{display:inline-block;padding:1px 7px;border:1px solid currentColor;border-radius:9px;font-size:11px;font-weight:600;white-space:nowrap}
.en-target{margin:4px 0 8px;padding:4px 8px;border-left:3px solid currentColor}
.en-ink{color:var(--jv-surface-primary-primaryText)}
.en-mut{color:var(--jv-surface-primary-secondaryText)}
.en-red{color:var(--jv-color-danger-tintText)}
.en-amb{color:var(--jv-color-warning-tintText)}
.en-ok{color:var(--jv-color-success-tintText)}
.en-blue{color:var(--jv-color-info-tintText)}
table{border-collapse:collapse;width:100%}
td{padding:4px 8px 4px 0;border-bottom:1px solid var(--jv-component-layout-borderColor);vertical-align:top}
";
}
