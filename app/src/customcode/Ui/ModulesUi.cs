namespace Closeveo;

using System.Linq;

public static class ModulesUi
{

    public static bool HasErp(AppDatabase db, IBusinessContext ctx)
    {
        try { return Scope.ErpTargets(db.ErpTargetSet, db, ctx).Any(x => x.Enabled); }
        catch (System.Exception) { return true; }
    }
}
