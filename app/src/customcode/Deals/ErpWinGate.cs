namespace Closeveo;

using System;
using System.Linq;

public static class ErpWinGate
{
    private const string WonStageCode = "7WON";

    public static bool ExportsOnWin(AppDatabase db, Deal deal)
    {
        if (deal == null) return false;
        try
        {
            var target = ErpTargets.ForDeal(db, deal);
            return target != null && target.AutoExportOnWon && target.Can(ErpCapabilities.Orders);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool MayWin(AppDatabase db, IBusinessContext ctx, Deal deal)
    {
        if (deal == null || TenantContext.IsTechnical(ctx)) return true;
        return !ExportsOnWinOfRequest(db, deal) || Access.CanOn(ctx, db, Permission.ErpExport, deal.Tenant);
    }

    private static bool ExportsOnWinOfRequest(AppDatabase db, Deal deal)
    {
        if (db == null) return ExportsOnWin(db, deal);
        var memo = OfRequest.GetOrCreateValue(db);
        var key = (deal.Product?.Id, deal.Tenant?.Id);
        if (memo.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < TenantContext.RequestKeep)
            return hit.Exports;
        var exports = ExportsOnWin(db, deal);
        memo[key] = (exports, DateTime.UtcNow);
        return exports;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AppDatabase, System.Collections.Concurrent.ConcurrentDictionary<(Guid?, Guid?), (bool Exports, DateTime At)>> OfRequest
        = new System.Runtime.CompilerServices.ConditionalWeakTable<AppDatabase, System.Collections.Concurrent.ConcurrentDictionary<(Guid?, Guid?), (bool Exports, DateTime At)>>();

    public static bool MaySave(AppDatabase db, IBusinessContext ctx, Deal deal)
    {
        if (deal == null || deal.DealStage?.Code != WonStageCode) return true;
        var id = deal.Id;
        var stored = db.DealSet.Where(d => d.Id == id).Select(d => d.DealStage.Code).FirstOrDefault();
        if (stored == WonStageCode) return true;

        if (TenantContext.IsTechnical(ctx) || !ExportsOnWin(db, deal) || Access.CanOn(ctx, db, Permission.ErpExport, deal.Tenant)) return true;
        throw new BusinessException(Refusal());
    }

    public static string Refusal() => App.Translations.ErpWin.ConfirmedByErpExporter;
}
