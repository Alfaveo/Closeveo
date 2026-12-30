namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

public static class KpiHtmlUtils
{

    private const string Ink = "#131b1f";
    private const string Mut = "#55626a";
    private const string Line = "#dfe5e3";
    private const string Brand = "#131b1f";
    private const string Accent = "#e9a23b";
    private const string Panel = "#f2f5f4";
    private const string Ok = "#1e6b4f";
    private const string Amb = "#8a4b08";
    private const string Red = "#a3261b";

    private const int MaxRedRows = 15;

    public static string Render(KpiUtils.KpiModel m)
    {
        var sb = new StringBuilder();
        sb.Append(Open());

        sb.Append($"<h2 style=\"font-family:Georgia,serif;font-size:20px;margin:0 0 4px\">{E(App.Translations.Kpi.SalesReport)}</h2>");
        sb.Append(H3(App.Translations.Kpi.TabOverview));
        sb.Append(Sub(Texts.Format(App.Translations.Kpi.PeriodSub, m.Period.Label)));
        sb.Append(OverviewTiles(m));
        sb.Append(NeedsAttention(m));
        sb.Append(OwnersTable(m));
        sb.Append(FlowBody(m));
        sb.Append(FunnelBody(m));
        sb.Append(ProductsBody(m));
        sb.Append(OutlookBody(m));
        sb.Append(HowToReadBody(m));
        sb.Append("</div>");
        return sb.ToString();
    }

    private static string Open() => $"<div style=\"font-family:Segoe UI,Arial,sans-serif;color:{Ink};line-height:1.45;max-width:1000px\">";

    private static string OverviewTiles(KpiUtils.KpiModel m)
    {
        var n = m.Now;
        var c = m.CompanyCurrency;
        var sb = new StringBuilder();
        sb.Append("<div style=\"display:flex;flex-wrap:wrap;gap:8px\">");
        sb.Append(Tile(App.Translations.Kpi.WonInPeriod, MoneyIn(m.Period.WonValueByCurrency, c),
            Texts.Format(App.Translations.Kpi.WonDealsCount, m.Period.DealsWon), Brand));
        sb.Append(Tile(App.Translations.Kpi.WeightedPipeline, MoneyIn(n.WeightedPipelineByCurrency, c), App.Translations.Kpi.AsOfToday, Brand));
        sb.Append(Tile(App.Translations.Kpi.ActiveDeals, n.DealsActive.ToString(), App.Translations.Kpi.AsOfToday, Brand));
        sb.Append(Tile(App.Translations.Kpi.NoNextStep, n.DealsWithoutNextStep.ToString(), App.Translations.Kpi.ShouldBeZero,
            n.DealsWithoutNextStep == 0 ? Ok : Red));
        sb.Append(Tile(App.Translations.Kpi.OverdueActivities, n.ActivitiesOverdue.ToString(), App.Translations.Kpi.PastDateOpen,
            n.ActivitiesOverdue == 0 ? Ok : Amb));
        sb.Append("</div>");
        return sb.ToString();
    }

    private static string NeedsAttention(KpiUtils.KpiModel m)
    {
        if (m.Now.Red.Count == 0 && m.Now.Amber.Count == 0)
            return "";

        var sb = new StringBuilder();
        sb.Append(H3(App.Translations.Kpi.NeedsAttention));

        if (m.Now.Red.Count > 0)
        {
            sb.Append($"<p style=\"margin:8px 0 4px;font-weight:700;color:{Red}\">{E(Texts.Format(App.Translations.Kpi.RedDeals, m.Now.Red.Count))}</p>");
            sb.Append(TableOpen(App.Translations.Kpi.ColDeal, App.Translations.Kpi.ColProduct, App.Translations.Kpi.ColSalesperson, App.Translations.Kpi.ColStage, App.Translations.Kpi.ColValue, App.Translations.Kpi.ColCcy, App.Translations.Kpi.ColWhy));
            foreach (var h in m.Now.Red.Take(MaxRedRows))
            {
                var product = h.Deal.Product;
                var stage = h.Deal.DealStage;
                sb.Append($"<tr><td style=\"{Td}\">{E(h.Deal.Name)}</td>"
                    + $"<td style=\"{Td}\">{E(product == null ? "" : product.Name)}</td>"
                    + $"<td style=\"{Td}\">{E(h.OwnerName)}</td>"
                    + $"<td style=\"{Td}\">{E(stage == null ? "" : stage.Name)}</td>"
                    + $"<td style=\"{TdNum}\">{Money(h.Deal.Value)}</td>"
                    + $"<td style=\"{TdNum};font-weight:400;color:{Mut}\">{E(ShortCurrency(h.Currency))}</td>"
                    + $"<td style=\"{Td};color:{Red}\">{E(string.Join(", ", h.Reasons))}</td></tr>");
            }
            sb.Append("</tbody></table>");
            if (m.Now.Red.Count > MaxRedRows)
                sb.Append(Small(E(Texts.Format(App.Translations.Kpi.MoreRed, m.Now.Red.Count - MaxRedRows))));
        }

        if (m.Now.Amber.Count > 0)
            sb.Append(Small(E(AmberLine(m))));

        return sb.ToString();
    }

    public static string AmberLine(KpiUtils.KpiModel m)
    {
        if (m.Now.Amber.Count == 0)
            return "";
        return Texts.Format(App.Translations.Kpi.AmberDeals, m.Now.Amber.Count) + " - "
            + string.Join("; ", m.Now.Amber.Take(6).Select(h => h.Deal.Name + " (" + string.Join(", ", h.Reasons) + ")"));
    }

    private static string OwnersTable(KpiUtils.KpiModel m)
    {
        var rows = m.Owners;
        if (rows == null || rows.Count == 0)
            return "";

        var sb = new StringBuilder();
        sb.Append(H3(App.Translations.Kpi.TabTeam));
        sb.Append(Sub(Texts.Format(App.Translations.Kpi.PeriodSub, m.Period.Label)));
        sb.Append(TableOpen("", App.Translations.Kpi.ColCalls, App.Translations.Kpi.ColOffers, App.Translations.Kpi.ColWon, App.Translations.Kpi.ColLost, App.Translations.Kpi.ColActive, App.Translations.Kpi.WeightedPipeline));
        foreach (var r in rows)
            sb.Append($"<tr><td style=\"{Td};font-weight:700\">{E(r.Label)}</td>"
                + $"<td style=\"{TdNum}\">{E(r.CallsDone.ToString())}</td>"
                + $"<td style=\"{TdNum}\">{E(r.OffersIssued.ToString())}</td>"
                + $"<td style=\"{TdNum}\">{E(r.DealsWon.ToString())}</td>"
                + $"<td style=\"{TdNum}\">{E(r.DealsLost.ToString())}</td>"
                + $"<td style=\"{TdNum}\">{E(r.DealsActive.ToString())}</td>"
                + $"<td style=\"{TdNum}\">{E(MoneyByCurrency(r.WeightedPipelineByCurrency, m.CompanyCurrency))}</td></tr>");
        sb.Append("</tbody></table>");
        return sb.ToString();
    }

    private static string FlowBody(KpiUtils.KpiModel m, bool heading = true)
    {
        var w = m.Period;

        var sb = new StringBuilder();
        if (heading)
        {
            sb.Append(H3(App.Translations.Kpi.WhatHappened));
            sb.Append(Sub(Texts.Format(App.Translations.Kpi.PeriodSub, w.Label)));
        }

        sb.Append(TableOpen("", w.Label));
        sb.Append(Row(App.Translations.Kpi.InquiriesCreated, w.InquiriesCreated.ToString()));
        foreach (var r in w.Sources)
            sb.Append(RowIndented(r.Label, r.Received.ToString()));
        sb.Append(Row(App.Translations.Kpi.CallsHeld, w.CallsDone.ToString()));
        sb.Append(RowIndented(App.Translations.Kpi.WithEvidence, w.CallsDone == 0 ? "-" : $"{w.EvidenceShare} %"));
        sb.Append(RowIndented(App.Translations.Kpi.RecordingNoTranscript, w.CallsWithAudioNoEvidence.ToString()));
        sb.Append(RowIndented(App.Translations.Kpi.NoStageOnCall, w.CallsWithoutStage.ToString()));
        sb.Append(Row(App.Translations.Kpi.QualificationCalls, w.QualificationCalls.ToString()));
        sb.Append(RowIndented(App.Translations.Kpi.MovedToNext, w.QualificationCalls == 0 ? "-" : $"{w.QualToNextShare} %"));
        sb.Append(RowIndented(App.Translations.Kpi.Disqualified, w.QualificationCalls == 0 ? "-" : $"{w.DisqualificationShare} %"));
        sb.Append(Row(App.Translations.Kpi.OffersIssued, w.OffersIssued.ToString()));
        sb.Append(Row(App.Translations.Kpi.MovesForward, Logged(w, w.StageMovesForward)));
        sb.Append(Row(App.Translations.Kpi.MovesBackward, Logged(w, w.StageMovesBackward)));
        sb.Append(Row(App.Translations.Kpi.DealsWon, Logged(w, w.DealsWon)));
        sb.Append(Row(App.Translations.Kpi.DealsLost, Logged(w, w.DealsLost)));
        sb.Append("</tbody></table>");

        if (FlowHasCaveats(m))
            sb.Append(SeeHowToRead());
        return sb.ToString();
    }

    private static string Logged(KpiUtils.KpiWindow w, int value)
    {
        return w.StageLogCoversWindow ? value.ToString() : value + "*";
    }

    private static bool FlowHasCaveats(KpiUtils.KpiModel m)
        => !m.Period.StageLogCoversWindow || m.DealsInWonStageWithoutLog > 0 || m.CallsNotOnDeal > 0 || m.Period.CallsWithoutStage > 0;

    private static string FunnelBody(KpiUtils.KpiModel m, bool heading = true)
    {
        var rows = m.Now.Funnel.Where(r => r.DealsInStage > 0 || r.MovedOn > 0 || r.Lost > 0).ToArray();

        var sb = new StringBuilder();
        if (heading)
        {
            sb.Append(H3(App.Translations.Kpi.StagesTitle));
            sb.Append(Sub(Texts.Format(App.Translations.Kpi.FunnelSub, m.Period.Label)));
        }
        if (rows.Length == 0)
        {
            sb.Append(Small(E(App.Translations.Kpi.NothingInWindow)));
            return sb.ToString();
        }

        var star = m.Period.StageLogCoversWindow ? "" : "*";
        sb.Append(TableOpen(App.Translations.Kpi.ColStage, App.Translations.Kpi.ColProb, App.Translations.Kpi.ColDeals, App.Translations.Kpi.ColMovedOn + star, App.Translations.Kpi.ColLost + star, App.Translations.Kpi.ColConversion + star, App.Translations.Kpi.ColMedianDays + "*"));
        foreach (var r in rows)
        {
            var conversion = r.MovedOn + r.Lost == 0 ? "-" : E(r.ConversionShare + " %");
            var median = r.DealsWithKnownEntry == 0
                ? "-"
                : E(r.MedianDaysInStage.ToString()) + $" <span style=\"font-weight:400;color:{Mut}\">({E(Texts.Format(App.Translations.Kpi.OfCount, r.DealsWithKnownEntry, r.DealsInStage))})</span>";

            sb.Append($"<tr><td style=\"{Td};font-weight:700\">{E(r.Stage)}</td>"
                + $"<td style=\"{TdNum};font-weight:400;color:{Mut}\">{E(r.Probability + " %")}</td>"
                + $"<td style=\"{TdNum}\">{E(r.DealsInStage.ToString())}</td>"
                + $"<td style=\"{TdNum};color:{Ok}\">{E(r.MovedOn.ToString())}</td>"
                + $"<td style=\"{TdNum};color:{Red}\">{E(r.Lost.ToString())}</td>"
                + $"<td style=\"{TdNum}\">{conversion}</td>"
                + $"<td style=\"{TdNum}\">{median}</td></tr>");
        }
        sb.Append("</tbody></table>");
        sb.Append(SeeHowToRead());
        return sb.ToString();
    }

    private static string ProductsBody(KpiUtils.KpiModel m, bool heading = true)
    {
        var rows = m.Products;
        var sb = new StringBuilder();
        if (heading)
        {
            sb.Append(H3(App.Translations.Kpi.ByProduct));
            sb.Append(Sub(Texts.Format(App.Translations.Kpi.BreakdownSub, m.Period.Label)));
        }
        if (rows == null || rows.Count == 0)
        {
            sb.Append(Small(E(App.Translations.Kpi.NoRows)));
            return sb.ToString();
        }

        sb.Append(TableOpen("", App.Translations.Kpi.ColCcy, App.Translations.Kpi.ColActive, App.Translations.Kpi.NoNextStep, App.Translations.Kpi.WeightedPipeline, App.Translations.Kpi.ColMoves, App.Translations.Kpi.ColOffers, App.Translations.Kpi.ColWonLost, App.Translations.Kpi.ColTranscripts));

        foreach (var r in rows)
        {
            var family = r.Kind == KpiUtils.SegmentKind.ProductFamily;
            var nameStyle = family ? $"{Td};font-weight:700;color:{Brand}" : $"{Td};font-weight:700";
            var label = family || string.IsNullOrEmpty(r.Currency) ? r.Label + "*" : r.Label;

            sb.Append($"<tr><td style=\"{nameStyle}\">{E(label)}</td>"
                + $"<td style=\"{TdNum};font-weight:400;color:{Mut}\">{E(ShortCurrency(r.Currency))}</td>"
                + $"<td style=\"{TdNum}\">{E(r.DealsActive.ToString())}</td>"
                + $"<td style=\"{TdNum};color:{(r.DealsWithoutNextStep == 0 ? Mut : Red)}\">{E(r.DealsWithoutNextStep.ToString())}</td>"
                + $"<td style=\"{TdNum}\">{E(MoneyByCurrency(r.WeightedPipelineByCurrency, m.CompanyCurrency))}</td>"
                + $"<td style=\"{TdNum}\">{E(r.StageMovesForward.ToString())}</td>"
                + $"<td style=\"{TdNum}\">{E(r.OffersIssued.ToString())}</td>"
                + $"<td style=\"{TdNum}\">{E(r.DealsWon + " / " + r.DealsLost)}</td>"
                + $"<td style=\"{TdNum}\">{(r.CallsDone == 0 ? "-" : E(r.EvidenceShare + " %"))}</td></tr>");
        }
        sb.Append("</tbody></table>");

        if (rows.Any(r => r.Kind == KpiUtils.SegmentKind.ProductFamily || string.IsNullOrEmpty(r.Currency)))
            sb.Append(SeeHowToRead());
        return sb.ToString();
    }

    private static string OutlookBody(KpiUtils.KpiModel m)
    {
        var sb = new StringBuilder();
        sb.Append(H3(App.Translations.Kpi.RevenueOutlook));
        sb.Append(Sub(Texts.Format(App.Translations.Kpi.OutlookSub, m.Period.Label)));
        sb.Append(PlanBlocks(m));
        sb.Append(PipelineTable(m));
        sb.Append(SalesResultsHtml.Render(m.Results));
        return sb.ToString();
    }

    private static string PlanBlocks(KpiUtils.KpiModel m)
    {
        var sb = new StringBuilder();

        var shown = m.Forecasts.Where(f => f.HasTarget || f.Weighted != 0m || f.Won != 0m).ToArray();
        if (shown.Length == 0)
            sb.Append(Small(E(App.Translations.Kpi.NothingInWindow)));

        foreach (var f in shown)
        {
            var main = f.Currency == m.CompanyCurrency;
            var box = main
                ? $"background:{Panel};border-left:5px solid {Accent}"
                : $"background:#fff;border:1px solid {Line}";
            sb.Append($"<div style=\"padding:14px 16px;{box};border-radius:9px;margin:0 0 10px\">");
            sb.Append($"<div style=\"font-size:11px;font-weight:800;letter-spacing:.08em;text-transform:uppercase;color:{Brand}\">{E(CurrencyLabel(f.Currency))}</div>");

            sb.Append("<div style=\"display:flex;flex-wrap:wrap;gap:22px;margin:6px 0 2px\">");
            if (f.HasTarget)
                sb.Append(Figure(App.Translations.Kpi.Plan, Money(f.Target), ReportPeriod.Label(f.TargetFrom, f.TargetTo)));
            sb.Append(Figure(App.Translations.Kpi.Estimate, Money(f.Weighted), App.Translations.Kpi.WeightedPipelineLower));
            sb.Append(Figure(App.Translations.Kpi.Won, Money(f.Won), f.HasTarget
                ? App.Translations.Kpi.InPlanPeriod
                : ReportPeriod.Label(f.TargetFrom, f.TargetTo)));
            sb.Append("</div>");

            if (f.HasTarget)
                sb.Append(PlanBar(f));
            else
                sb.Append($"<div style=\"font-size:12px;color:{Mut}\">{E(App.Translations.Kpi.NoPlan)}</div>");

            sb.Append($"<div style=\"font-size:12px;color:{Mut};margin-top:6px\">"
                + E(Texts.Format(App.Translations.Kpi.CommitProbableEarly, Money(f.Commit), Money(f.Probable), Money(f.Early))
                    + (f.DealsWithoutValue > 0 ? "*" : "")) + "</div>");

            sb.Append("</div>");
        }
        return sb.ToString();
    }

    private static string PipelineTable(KpiUtils.KpiModel m, bool emptyNote = false)
    {
        var sb = new StringBuilder();
        var n = m.Now;
        if (n.WeightedPipelineByCurrency.Count == 0 && emptyNote)
            sb.Append(Small(E(App.Translations.Kpi.NothingInWindow)));
        if (n.WeightedPipelineByCurrency.Count > 0)
        {
            sb.Append(TableOpen(App.Translations.Kpi.Pipeline, App.Translations.Kpi.FullValue, App.Translations.Kpi.Weighted));
            foreach (var kv in KpiUtils.CompanyFirst(n.WeightedPipelineByCurrency, m.CompanyCurrency))
            {
                n.PipelineByCurrency.TryGetValue(kv.Key, out var full);
                sb.Append($"<tr><td style=\"{Td}\">{E(CurrencyLabel(kv.Key))}</td>"
                    + $"<td style=\"{TdNum}\">{Money(full)}</td>"
                    + $"<td style=\"{TdNum}\">{Money(kv.Value)}</td></tr>");
            }
            sb.Append("</tbody></table>");
        }

        if (m.Forecasts.Any(f => f.DealsWithoutValue > 0) || n.WeightedPipelineByCurrency.Count > 1)
            sb.Append(SeeHowToRead());
        return sb.ToString();
    }

    private static string PlanBar(KpiUtils.KpiForecast f)
    {
        if (f.Target <= 0m)
            return "";

        var wonPart = Pct(f.Won, f.Target);
        var estimatePart = Math.Max(0, Math.Min(100 - wonPart, Pct(f.Weighted, f.Target)));
        var color = f.Won + f.Weighted >= f.Target ? Ok : Amb;

        var sb = new StringBuilder();
        sb.Append($"<div style=\"height:10px;background:#fff;border:1px solid {Line};border-radius:5px;overflow:hidden;margin:6px 0 2px\">");
        sb.Append($"<span style=\"display:inline-block;height:10px;width:{wonPart}%;background:{Ok}\"></span>");
        sb.Append($"<span style=\"display:inline-block;height:10px;width:{estimatePart}%;background:{color};opacity:.45\"></span>");
        sb.Append("</div>");
        sb.Append($"<div style=\"font-size:11px;color:{Mut}\">{E(Texts.Format(App.Translations.Kpi.PlanCoverage, wonPart, Pct(f.Won + f.Weighted, f.Target)))}</div>");
        return sb.ToString();
    }

    private static string HowToReadBody(KpiUtils.KpiModel m, bool heading = true)
    {
        var sb = new StringBuilder();
        if (heading)
        {
            sb.Append(H3(App.Translations.Kpi.HowToRead));
            sb.Append(Sub(Texts.Format(App.Translations.Kpi.HowToReadSub, m.Period.Label)));
        }

        sb.Append(H4(App.Translations.Kpi.CaveatsTitle));
        foreach (var c in Caveats(m))
            sb.Append(Note(c));

        sb.Append(H4(App.Translations.Kpi.Legend));
        sb.Append(Sub(App.Translations.Kpi.LegendSub));
        sb.Append($"<div style=\"font-size:12px;color:{Ink}\">");

        sb.Append(Entry(App.Translations.Kpi.Leg1Name,
            App.Translations.Kpi.Leg1What,
            App.Translations.Kpi.Leg1Source,
            Texts.Format(App.Translations.Kpi.Leg1Caveat, m.Now.DealsWithoutValue, m.Now.DealsActive)));

        sb.Append(Entry(App.Translations.Kpi.Leg2Name,
            App.Translations.Kpi.Leg2What,
            App.Translations.Kpi.Leg2Source,
            App.Translations.Kpi.Leg2Caveat));

        sb.Append(Entry(App.Translations.Kpi.Leg3Name,
            App.Translations.Kpi.Leg3What,
            App.Translations.Kpi.Leg3Source,
            App.Translations.Kpi.Leg3Caveat));

        sb.Append(Entry(App.Translations.Kpi.Leg4Name,
            App.Translations.Kpi.Leg4What,
            App.Translations.Kpi.Leg4Source,
            App.Translations.Kpi.Leg4Caveat));

        sb.Append(Entry(App.Translations.Kpi.Leg5Name,
            App.Translations.Kpi.Leg5What,
            App.Translations.Kpi.Leg5Source,
            App.Translations.Kpi.Leg5Caveat));

        sb.Append(Entry(App.Translations.Kpi.Leg6Name,
            App.Translations.Kpi.Leg6What,
            App.Translations.Kpi.Leg6Source,
            App.Translations.Kpi.Leg6Caveat));

        sb.Append(Entry(App.Translations.Kpi.Leg7Name,
            App.Translations.Kpi.Leg7What,
            App.Translations.Kpi.Leg7Source,
            App.Translations.Kpi.Leg7Caveat));

        sb.Append(Entry(App.Translations.Kpi.Leg8Name,
            App.Translations.Kpi.Leg8What,
            App.Translations.Kpi.Leg8Source,
            App.Translations.Kpi.Leg8Caveat));

        sb.Append(Entry(App.Translations.Kpi.Leg9Name,
            App.Translations.Kpi.Leg9What,
            App.Translations.Kpi.Leg9Source,
            App.Translations.Kpi.Leg9Caveat));

        sb.Append(Entry(Texts.Format(App.Translations.Kpi.Leg10Name, KpiUtils.StaleDaysRed),
            App.Translations.Kpi.Leg10What,
            App.Translations.Kpi.Leg10Source,
            Texts.Format(App.Translations.Kpi.Leg10Caveat, KpiUtils.StaleDaysAmber, KpiUtils.StaleDaysRed, KpiUtils.MaxStayRepeats + 1)));

        sb.Append(Entry(App.Translations.Kpi.Leg11Name,
            App.Translations.Kpi.Leg11What,
            App.Translations.Kpi.Leg11Source,
            App.Translations.Kpi.Leg11Caveat));

        sb.Append(Entry(App.Translations.Kpi.Leg12Name,
            App.Translations.Kpi.Leg12What,
            App.Translations.Kpi.Leg12Source,
            App.Translations.Kpi.Leg12Caveat));

        sb.Append(Entry(App.Translations.Kpi.Leg13Name,
            App.Translations.Kpi.Leg13What,
            App.Translations.Kpi.Leg13Source,
            App.Translations.Kpi.Leg13Caveat));

        sb.Append(Entry(App.Translations.Kpi.Leg14Name,
            App.Translations.Kpi.Leg14What,
            App.Translations.Kpi.Leg14Source,
            App.Translations.Kpi.Leg14Caveat));

        sb.Append("</div>");
        return sb.ToString();
    }

    private static List<string> Caveats(KpiUtils.KpiModel m)
    {
        var notes = new List<string>();
        var w = m.Period;

        if (!w.StageLogCoversWindow)
        {
            var since = m.StageLogEarliest.HasValue
                ? Texts.Format(App.Translations.Kpi.LogStarts, $"{m.StageLogEarliest.Value:d.M.yyyy}")
                : App.Translations.Kpi.LogEmpty;
            var detail = Texts.Format(App.Translations.Kpi.Covers, w.Label, w.StageLogDaysCovered, w.Days);
            notes.Add("* " + E(Texts.Format(App.Translations.Kpi.StarNote, since, detail)));
        }

        if (m.DealsInWonStageWithoutLog > 0)
            notes.Add(E(Texts.Format(App.Translations.Kpi.WonWithoutLog, m.DealsInWonStageWithoutLog)));

        if (m.CallsNotOnDeal > 0)
            notes.Add(E(Texts.Format(App.Translations.Kpi.CallsNotOnDeal, m.CallsNotOnDeal)));

        if (w.CallsWithoutStage > 0)
            notes.Add(E(Texts.Format(App.Translations.Kpi.CallsWithoutStage, w.CallsWithoutStage, w.CallsDone, w.Label)));

        notes.Add(E(App.Translations.Kpi.MedianNote));

        if (m.Products.Any(r => r.Kind == KpiUtils.SegmentKind.ProductFamily))
            notes.Add(E(App.Translations.Kpi.FamilyTotalNote));
        if (m.Products.Any(r => string.IsNullOrEmpty(r.Currency)))
            notes.Add(E(App.Translations.Kpi.MixedCurrencyNote));

        notes.Add(E(App.Translations.Kpi.RevenueOutlookSub));
        foreach (var f in m.Forecasts.Where(f => f.DealsWithoutValue > 0))
            notes.Add(E(Texts.Format(App.Translations.Kpi.NoValueNote, f.DealsWithoutValue, f.DealsCounted, CurrencyLabel(f.Currency))));
        if (m.Now.WeightedPipelineByCurrency.Count > 1)
            notes.Add(E(App.Translations.Kpi.OneRowPerCurrency));

        if (m.Results != null && m.Results.StageLogEarliest.HasValue && m.Results.StageLogEarliest.Value > m.Results.From)
            notes.Add(E(Texts.Format(App.Translations.Kpi.LogStartsInside, $"{m.Results.StageLogEarliest:d.M.yyyy}")));

        if (m.UnassignedActiveDeals > 0)
            notes.Add(E(Texts.Format(App.Translations.Kpi.UnassignedNote, m.UnassignedActiveDeals)));

        notes.Add(E(App.Translations.Kpi.PreviousPeriodNote));
        notes.Add(E(App.Translations.Kpi.WeekNote));
        return notes;
    }

    private static string Entry(string name, string what, string source, string caveat)
    {
        return $"<div style=\"margin:0 0 10px;padding-left:10px;border-left:2px solid {Line}\">"
            + $"<b>{E(name)}</b> - {E(what)}<br>"
            + $"<span style=\"color:{Mut}\">{E(App.Translations.Kpi.Source)} {E(source)}</span><br>"
            + $"<span style=\"color:{Amb}\">{E(App.Translations.Kpi.Caveat)} {E(caveat)}</span></div>";
    }

    private const string Td = "padding:7px 10px;border-bottom:1px solid #dfe5e3;font-size:13px";
    private const string TdNum = "padding:7px 10px;border-bottom:1px solid #dfe5e3;font-size:13px;text-align:right;font-weight:700";

    private static string Row(string label, string value)
    {
        return $"<tr><td style=\"{Td};font-weight:600\">{E(label)}</td><td style=\"{TdNum}\">{E(value)}</td></tr>";
    }

    private static string RowIndented(string label, string value)
    {
        return $"<tr><td style=\"{Td};padding-left:26px;color:{Mut}\">└ {E(label)}</td>"
            + $"<td style=\"{TdNum};font-weight:400;color:{Mut}\">{E(value)}</td></tr>";
    }

    private static string TableOpen(params string[] cols)
    {
        var sb = new StringBuilder();
        sb.Append("<table style=\"width:100%;border-collapse:collapse;margin:8px 0 4px\"><thead><tr>");
        for (int i = 0; i < cols.Length; i++)
            sb.Append($"<th style=\"padding:7px 10px;border-bottom:2px solid {Line};font-size:11px;text-transform:uppercase;"
                + $"letter-spacing:.05em;color:{Mut};text-align:{(i == 0 ? "left" : "right")}\">{E(cols[i])}</th>");
        sb.Append("</tr></thead><tbody>");
        return sb.ToString();
    }

    private static string Figure(string label, string value, string hint)
    {
        return "<div>"
            + $"<div style=\"font-size:11px;text-transform:uppercase;letter-spacing:.06em;color:{Mut}\">{E(label)}</div>"
            + $"<div style=\"font-family:Georgia,serif;font-size:26px;font-weight:800;line-height:1.1\">{E(value)}</div>"
            + (string.IsNullOrEmpty(hint) ? "" : $"<div style=\"font-size:11px;color:{Mut}\">{E(hint)}</div>")
            + "</div>";
    }

    private static string Tile(string label, string value, string hint, string color)
    {
        return $"<div style=\"flex:1 1 170px;padding:12px 14px;background:#fff;border:1px solid {Line};"
            + $"border-left:4px solid {(color == Brand ? Accent : color)};border-radius:8px\">"
            + $"<div style=\"font-size:11px;text-transform:uppercase;letter-spacing:.06em;color:{Mut}\">{E(label)}</div>"
            + $"<div style=\"font-family:Georgia,serif;font-size:22px;font-weight:800;color:{color}\">{E(value)}</div>"
            + (string.IsNullOrEmpty(hint) ? "" : $"<div style=\"font-size:11px;color:{Mut}\">{E(hint)}</div>")
            + "</div>";
    }

    private static string H3(string t)
    {
        return $"<h3 style=\"font-family:Georgia,serif;font-size:15px;margin:26px 0 2px\">{E(t)}</h3>";
    }

    private static string H4(string t)
    {
        return $"<h4 style=\"font-size:13px;margin:16px 0 4px\">{E(t)}</h4>";
    }

    private static string Sub(string t)
    {
        return $"<p style=\"margin:0 0 8px;color:{Mut};font-size:12px\">{E(t)}</p>";
    }

    private static string Small(string html)
    {
        return $"<p style=\"margin:6px 0;color:{Mut};font-size:12px\">{html}</p>";
    }

    private static string SeeHowToRead() => Small(E(App.Translations.Kpi.SeeHowToRead));

    private static string Note(string t)
    {
        return $"<p style=\"margin:8px 0;padding:9px 12px;background:{Panel};border-left:4px solid {Mut};"
            + $"border-radius:0 6px 6px 0;font-size:12px;color:{Mut}\">{t}</p>";
    }

    public static string Money(decimal v)
    {
        return Math.Round(v).ToString("N0", new System.Globalization.CultureInfo("en-US"));
    }

    public static string MoneyIn(Dictionary<string, decimal> byCurrency, string currency)
    {
        decimal v = 0m;
        if (byCurrency != null && !string.IsNullOrEmpty(currency))
            byCurrency.TryGetValue(currency, out v);
        return string.IsNullOrEmpty(currency) ? Money(v) : Money(v) + " " + ShortCurrency(currency);
    }

    public static string MoneyByCurrency(Dictionary<string, decimal> byCurrency, string company)
    {
        if (byCurrency == null || byCurrency.Count == 0)
            return "0";

        var carrying = KpiUtils.CompanyFirst(byCurrency, company)
            .Where(x => Math.Round(x.Value) != 0m)
            .ToArray();
        if (carrying.Length == 0)
            return "0";
        if (carrying.Length == 1)
            return Money(carrying[0].Value);

        return string.Join(" · ", carrying.Select(x => Money(x.Value) + " " + ShortCurrency(x.Key)));
    }

    public static string OtherCurrencies(Dictionary<string, decimal> byCurrency, string company)
    {
        if (byCurrency == null)
            return "";
        return string.Join(" · ", KpiUtils.CompanyFirst(byCurrency, company)
            .Where(x => x.Key != company && Math.Round(x.Value) != 0m)
            .Select(x => Money(x.Value) + " " + ShortCurrency(x.Key)));
    }

    public static int Pct(decimal part, decimal whole)
    {
        if (whole <= 0m) return 0;
        return (int)Math.Max(0m, Math.Min(100m, Math.Round(part * 100m / whole)));
    }

    public static string CurrencyLabel(string code)
    {
        return code == KpiUtils.NoCurrency ? App.Translations.Kpi.NoCurrency : code;
    }

    public static string ShortCurrency(string code)
    {
        if (string.IsNullOrEmpty(code)) return App.Translations.Kpi.Mixed;
        return code == KpiUtils.NoCurrency ? "-" : code;
    }

    private static string E(string s) => Html.E(s);
}
