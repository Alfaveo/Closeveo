namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

public static class ErpBackfill
{
    public sealed class Result
    {
        public int Activities;
        public int Deals;
        public int Recorded;
        public int Skipped;
        public List<string> Notes = new List<string>();

        public string Describe() =>
            $"{Activities} audit activities on {Deals} deals read, {Recorded} ledger rows recorded, {Skipped} already present or unreadable"
            + (Notes.Count > 0 ? ". " + string.Join("; ", Notes.Take(40)) + (Notes.Count > 40 ? "; ..." : "") : ".");
    }

    private static readonly string[] AuditNames = { "Export to FlowERP", "Export do FlowERP" };

    public static Result Run(AppDatabase db, string system = null, bool dryRun = false)
    {
        system ??= "FlowERP";
        var result = new Result();

        var audits = db.ActivitySet
            .Where(a => a.Deal != null && a.ActivitySummary != null && a.ActivitySummary != "")
            .ToList()
            .Where(a => a.Type?.Code == "API" && AuditNames.Any(n => string.Equals((a.Name ?? "").Trim(), n, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(a => a.DateCreated)
            .ToList();
        result.Activities = audits.Count;
        result.Deals = audits.Select(a => a.Deal.Id).Distinct().Count();

        foreach (var audit in audits)
        {
            var deal = audit.Deal;
            JsonElement root;
            try
            {
                root = JsonDocument.Parse(audit.ActivitySummary).RootElement;
            }
            catch (Exception ex)
            {
                result.Skipped++;
                result.Notes.Add($"{ErpMapper.DealLabel(deal)}: summary is not JSON ({ex.Message})");
                continue;
            }

            var company = deal.Company;
            var dealKey = deal.Id.ToString();
            var rows = new List<(string Kind, string LocalId, string ErpId, string Number, string Detail)>();

            var companyId = Str(root, "companyId");
            if (companyId != null && company != null)
                rows.Add((ErpLedger.KindCompany, company.Id.ToString(), companyId, null, company.Name));

            var saleId = Str(root, "saleId");
            if (saleId != null)
                rows.Add((ErpLedger.KindSale, dealKey, saleId, null, null));

            var priceListId = Str(root, "priceListId");
            if (priceListId != null && company != null)
                rows.Add((ErpLedger.KindPriceList, "CUSTOMER:" + company.Id, priceListId, null, "customer price list"));

            if (root.TryGetProperty("documents", out var documents) && documents.ValueKind == JsonValueKind.Array)
            {
                var i = 0;
                foreach (var doc in documents.EnumerateArray())
                {
                    i++;
                    var lines = doc.TryGetProperty("lines", out var l) && l.ValueKind == JsonValueKind.Array
                        ? string.Join(", ", l.EnumerateArray().Select(x => x.ToString())) : "";
                    var orderId = Str(doc, "orderId");
                    var offerId = Str(doc, "offerId");
                    if (orderId != null)
                        rows.Add((ErpLedger.KindOrder, $"{dealKey}:{i}", orderId, null, lines));
                    if (offerId != null)
                        rows.Add((ErpLedger.KindOffer, $"{dealKey}:{i}", offerId, null, lines));
                }
            }

            var offerNumber = Str(root, "offerNumber");
            if (offerNumber != null)
                rows.Add((ErpLedger.KindOffer, $"{dealKey}:legacy", "", offerNumber, "legacy export (number only)"));

            if (root.TryGetProperty("serviceIds", out var services) && services.ValueKind == JsonValueKind.Object)
                foreach (var p in services.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.Value.GetString()))
                        rows.Add((ErpLedger.KindService, p.Name, p.Value.GetString(), null, p.Name));

            foreach (var row in rows)
            {
                var existing = ErpLedger.Find(db, system, row.Kind, row.LocalId);
                if (existing != null)
                {
                    result.Skipped++;
                    continue;
                }

                if (row.ErpId.Length > 0 && ErpLedger.FindByErpId(db, system, row.Kind, row.ErpId) != null)
                {
                    result.Skipped++;
                    continue;
                }
                if (dryRun)
                {
                    result.Recorded++;
                    result.Notes.Add($"{ErpMapper.DealLabel(deal)}: would record {row.Kind} {row.LocalId} = {row.ErpId}{(row.Number != null ? " #" + row.Number : "")}");
                    continue;
                }
                ErpLedger.Record(db, system, row.Kind, row.LocalId, row.ErpId, deal, company,
                    number: row.Number, state: "BACKFILL", detail: row.Detail);
                result.Recorded++;
            }
        }

        App.Log.Info($"ErpBackfill: {result.Describe()}");
        return result;
    }

    private static string Str(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v))
            return null;
        if (v.ValueKind == JsonValueKind.String)
            return string.IsNullOrWhiteSpace(v.GetString()) ? null : v.GetString().Trim();
        if (v.ValueKind == JsonValueKind.Number)
            return v.GetRawText();
        return null;
    }
}
