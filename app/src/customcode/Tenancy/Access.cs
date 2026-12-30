namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class Access
{
    public const string RoleOwner = "OWNER";
    public const string RoleAdmin = "ADMIN";
    public const string RoleMember = "MEMBER";
    public const string RoleReadOnly = "READONLY";
    public const string RoleExternal = "EXTERNAL";

    public static string[] RolesFor(Permission p)
    {
        switch (p?.Code)
        {
            case nameof(Permission.ErpExport):
            case nameof(Permission.ApiStepConfirm):
            case nameof(Permission.OfferSend):
            case nameof(Permission.OrderConfirm):
            case nameof(Permission.OrderCancel):
                return new[] { RoleOwner, RoleAdmin, RoleMember };
            case nameof(Permission.PricesView):
            case nameof(Permission.ReportsView):
                return new[] { RoleOwner, RoleAdmin, RoleMember, RoleReadOnly };
            default:
                return new[] { RoleOwner, RoleAdmin };
        }
    }

    public static bool RoleAllows(TenantMembership membership, Permission p)
    {
        if (membership == null || !membership.Active || p == null) return false;
        if (RolesFor(p).Contains(membership.Role?.Code ?? "")) return true;
        var tenantId = membership.Tenant?.Id;
        return (membership.Roles ?? new List<Role>())
            .Where(r => r.Tenant != null && r.Tenant.Id == tenantId)
            .Any(r => (r.Permissions ?? new List<Permission>()).Any(x => x.Id == p.Id));
    }

    public static bool Evaluate(BusinessUser user, TenantMembership membership, Permission p)
        => user != null && RoleAllows(membership, p);

    public static bool Can(IBusinessContext ctx, AppDatabase db, Permission p)
    {
        if (ctx?.User == null || p == null) return false;
        if (TenantContext.IsTechnical(ctx)) return true;
        var tenant = TenantContext.Current(db, ctx);
        return tenant != null && Evaluate(ctx.User, TenantContext.Membership(db, ctx, tenant), p);
    }

    public static bool CanOn(IBusinessContext ctx, AppDatabase db, Permission p, Tenant recordTenant)
    {
        if (ctx?.User == null || p == null) return false;
        if (TenantContext.IsTechnical(ctx))
            return TenantContext.IsMemberOf(db, ctx, recordTenant);
        return recordTenant != null && Evaluate(ctx.User, TenantContext.Membership(db, ctx, recordTenant), p);
    }

    public static bool CanManageConfig(IBusinessContext ctx, AppDatabase db)
        => Can(ctx, db, Permission.ConfigManage);

    public static bool MayWrite(IBusinessContext ctx, AppDatabase db)
    {
        if (ctx?.User == null) return false;
        if (TenantContext.IsTechnical(ctx)) return true;
        var role = RoleCode(db, ctx);
        if (role == RoleOwner || role == RoleAdmin || role == RoleMember) return true;
        return Operator.SeesAllTenants(db, ctx);
    }

    public static void Require(IBusinessContext ctx, AppDatabase db, Permission p)
    {
        if (!Can(ctx, db, p))
            throw new BusinessException(Refusal(p));
    }

    public static void RequireOn(IBusinessContext ctx, AppDatabase db, Permission p, Tenant recordTenant)
    {
        if (!CanOn(ctx, db, p, recordTenant))
            throw new BusinessException(Refusal(p));
    }

    public static string Refusal(Permission p) =>
        $"You are not allowed to do this ({p?.Code}): it needs the tenant role {string.Join(" or ", RolesFor(p))} (or a role of the membership that grants it). Ask the tenant administrator.";

    public static string RoleCode(AppDatabase db, IBusinessContext ctx)
    {
        if (ctx?.User == null) return "";
        if (TenantContext.IsTechnical(ctx)) return RoleAdmin;
        var t = TenantContext.Current(db, ctx);
        return TenantContext.Membership(db, ctx, t)?.Role?.Code ?? "";
    }

    public static bool ManagesCurrentTenant(AppDatabase db, IBusinessContext ctx)
    {
        if (ctx?.User == null || TenantContext.IsTechnical(ctx)) return false;
        var code = RoleCode(db, ctx);
        return code == RoleOwner || code == RoleAdmin;
    }

}
