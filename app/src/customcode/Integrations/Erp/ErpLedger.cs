namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class ErpLedger
{
    public const string KindCompany = "COMPANY";
    public const string KindContact = "CONTACT";
    public const string KindService = "SERVICE";
    public const string KindPriceList = "PRICELIST";
    public const string KindSale = "SALE";
    public const string KindOrder = "ORDER";
    public const string KindOffer = "OFFER";
    public const string KindInvoice = "INVOICE";
    public const string KindLine = "LINE";
    public const string KindSubscription = "SUBSCRIPTION";
    public const string KindCursor = "CURSOR";

    public static ErpLink Find(AppDatabase db, string system, string kind, string localId) =>
        db.ErpLinkSet.FirstOrDefault(x => x.ErpSystem == system && x.Kind == kind && x.LocalId == localId);

    public static ErpLink FindByErpId(AppDatabase db, string system, string kind, string erpId) =>
        string.IsNullOrEmpty(erpId) ? null : db.ErpLinkSet.FirstOrDefault(x => x.ErpSystem == system && x.Kind == kind && x.ErpId == erpId);

    public static List<ErpLink> OfKind(AppDatabase db, string system, string kind) =>
        db.ErpLinkSet.Where(x => x.ErpSystem == system && x.Kind == kind).ToList();

    public static List<ErpLink> OfDeal(AppDatabase db, string system, Deal deal, string kind = null) =>
        db.ErpLinkSet.Where(x => x.ErpSystem == system && x.Deal == deal && (kind == null || x.Kind == kind)).ToList();

    public static List<ErpLink> OfCompany(AppDatabase db, string system, Company company, string kind = null) =>
        db.ErpLinkSet.Where(x => x.ErpSystem == system && x.Company == company && (kind == null || x.Kind == kind)).ToList();

    public static ErpLink Record(AppDatabase db, string system, string kind, string localId, string erpId,
        Deal deal = null, Company company = null, string code = null, string number = null, string fingerprint = null,
        string state = null, string detail = null)
    {
        var row = Find(db, system, kind, localId);
        if (row == null)
            row = db.ErpLinkSet.Add(new ErpLink { ErpSystem = system, Kind = kind, LocalId = localId, Tenant = TenantOfSystem(db, system, deal, company) });
        else if (row.Tenant == null)
            row.Tenant = TenantOfSystem(db, system, deal, company);

        row.ErpId = erpId ?? "";
        if (code != null) row.Code = code;
        if (number != null) row.ErpNumber = number;
        if (fingerprint != null) row.Fingerprint = fingerprint;
        if (state != null) row.State = state;
        if (detail != null) row.Detail = detail;
        if (deal != null) row.Deal = deal;
        if (company != null) row.Company = company;
        row.SyncedAt = DateTime.Now;
        row.LastError = "";

        db.SaveChangesWithoutEventPropagation();
        return row;
    }

    public static Tenant TenantOfSystem(AppDatabase db, string system, Deal deal = null, Company company = null)
        => ErpTargets.ByCode(db, system)?.TenantEntity ?? deal?.Tenant ?? company?.Tenant ?? TenantMatch.TenantOf(db);

    public static void Fail(AppDatabase db, ErpLink row, string error)
    {
        if (row == null)
            return;
        try
        {
            row.LastError = error ?? "";
            db.SaveChangesWithoutEventPropagation();
        }
        catch (Exception ex)
        {
            App.Log.Warning($"ErpLedger: could not store the error on {row.Kind} {row.LocalId}: {ex.Message}");
        }
    }
}
