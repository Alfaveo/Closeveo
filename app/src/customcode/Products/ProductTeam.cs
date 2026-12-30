namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class ProductTeam
{
    private const int MaxDepth = 8;

    public static List<AppUser> Of(Product product)
    {
        var list = new List<AppUser>();
        if (product == null)
            return list;
        try
        {
            foreach (var u in product.Members ?? Enumerable.Empty<AppUser>())
                if (u != null && !list.Any(x => x.Id == u.Id))
                    list.Add(u);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"ProductTeam.Of: the members of product '{product.Name}' could not be read: {ex.Message}");
        }
        return list;
    }

    public static bool IsMember(Product product, IBusinessContext ctx)
    {
        var account = ctx?.User;
        if (account == null)
            return false;
        var seen = 0;
        for (var p = product; p != null && seen < MaxDepth; p = p.ParentProduct, seen++)
            if (Of(p).Any(u => u.Account != null && u.Account.Id == account.Id))
                return true;
        return false;
    }

    public static List<Guid> ProductIdsOf(AppDatabase db, Guid? appUserId)
    {
        var ids = new List<Guid>();
        if (db == null || appUserId == null)
            return ids;
        try
        {
            var me = appUserId.Value;
            ids.AddRange(db.ProductSet.Where(p => p.Members.Any(u => u.Id == me)).Select(p => p.Id).ToList());
            var level = ids.ToList();
            for (var depth = 0; level.Count > 0 && depth < MaxDepth; depth++)
            {
                var parents = level;
                level = db.ProductSet.Where(p => p.ParentProduct != null && parents.Contains(p.ParentProduct.Id))
                    .Select(p => p.Id).ToList().Where(id => !ids.Contains(id)).ToList();
                ids.AddRange(level);
            }
        }
        catch (Exception ex)
        {
            App.Log.Warning($"ProductTeam.ProductIdsOf: the products of user {appUserId} could not be read: {ex.Message}");
        }
        return ids;
    }

    public static string Describe(Product product)
        => string.Join(", ", Of(product).Select(u => (u.Name ?? "").Trim()).Where(n => n.Length > 0));

    public static string ProductsOf(AppDatabase db, AppUser user)
    {
        if (db == null || user == null)
            return "";
        var id = user.Id;
        return string.Join(", ", db.ProductSet.Where(p => p.Members.Any(u => u.Id == id)).Select(p => p.Name).ToList()
            .Select(n => (n ?? "").Trim()).Where(n => n.Length > 0).OrderBy(n => n));
    }
}
