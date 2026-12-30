namespace Closeveo;

using System;
using System.Linq;

public static class Operator
{
    public static bool HasOperatorClaim(BusinessUser user)
    {
        if (user == null) return false;
        return user.HasClaim(App.Security.Claims.SuperAdmin);
    }

    public static Tenant TenantOf(AppDatabase db)
    {
        var code = InstanceConfig.OperatorTenantCode;
        if (db == null || code.Length == 0) return null;
        return db.TenantSet.FirstOrDefault(t => t.Code == code && t.Active);
    }

    public static bool Is(AppDatabase db, IBusinessContext ctx)
    {
        var user = ctx?.User;
        if (user == null || TenantContext.IsTechnical(ctx)) return false;
        bool result;
        if (!HasOperatorClaim(user)) result = false;
        else if (TenantContext.NoTenantYet(db)) result = true;
        else
        {
            var op = TenantOf(db);
            if (op == null) result = false;
            else
            {
                var m = TenantContext.Membership(db, ctx, op);
                result = m != null && m.Role != null && (m.Role.Code == Access.RoleOwner || m.Role.Code == Access.RoleAdmin);
            }
        }
        return result;
    }

    public static bool IsDeveloper(AppDatabase db, IBusinessContext ctx) => Is(db, ctx);

    public static bool SeesAllTenants(AppDatabase db, IBusinessContext ctx) => Is(db, ctx);

    public static void Require(AppDatabase db, IBusinessContext ctx)
    {
        if (!Is(db, ctx))
            throw new BusinessException(App.Translations.Tenancy.OnlyOperatorInstanceMayDo);
    }
}
