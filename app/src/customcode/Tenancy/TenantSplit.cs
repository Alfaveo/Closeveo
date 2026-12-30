namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class TenantSplit
{
    public static int Finish(AppDatabase db)
    {
        var rows = db.TenantCopySet.ToList();
        if (rows.Count == 0) return 0;
        foreach (var group in rows.GroupBy(r => r.Tenant.Id).ToList())
            FinishTenant(db, group.First().Tenant, group.ToList());
        foreach (var row in rows) db.TenantCopySet.Delete(row);
        db.SaveChanges();
        return rows.Count;
    }

    private static void FinishTenant(AppDatabase db, Tenant tenant, List<TenantCopy> rows)
    {
        var map = rows.ToDictionary(r => Guid.Parse(r.OriginalId), r => Guid.Parse(r.CopyId));
        IEnumerable<(Guid From, Guid To)> Fresh(string kind) =>
            rows.Where(r => r.Kind == kind && r.Fresh).Select(r => (Guid.Parse(r.OriginalId), Guid.Parse(r.CopyId)));
        List<Guid> Originals(string kind) => rows.Where(r => r.Kind == kind).Select(r => Guid.Parse(r.OriginalId)).ToList();
        var members = db.TenantMembershipSet.Where(m => m.Tenant == tenant && m.Active).Select(m => m.User.Id).ToList().ToHashSet();

        foreach (var (from, to) in Fresh("Role"))
            Fill(db.RoleSet.First(r => r.Id == to).Permissions, db.RoleSet.First(r => r.Id == from).Permissions.ToList());
        foreach (var (from, to) in Fresh("Product"))
        {
            var source = db.ProductSet.First(p => p.Id == from);
            var copy = db.ProductSet.First(p => p.Id == to);
            Fill(copy.Members, source.Members.ToList().Where(u => members.Contains(u.Id)));
            CopyFile(source.Logo, copy.Logo);
            CopyFile(source.RefLogo, copy.RefLogo);
            CopyFile(source.ProductCSSFile, copy.ProductCSSFile);
        }
        foreach (var (from, to) in Fresh("Territory"))
            Fill(db.TerritorySet.First(t => t.Id == to).Salespeople, db.TerritorySet.First(t => t.Id == from).Salespeople.ToList().Where(u => members.Contains(u.Id)));
        foreach (var (from, to) in Fresh("DefaultActivity"))
            Fill(db.DefaultActivitySet.First(a => a.Id == to).ImplicitAfterType, db.DefaultActivitySet.First(a => a.Id == from).ImplicitAfterType.ToList());
        foreach (var (from, to) in Fresh("ActivityRules"))
        {
            var source = db.ActivityRulesSet.First(r => r.Id == from);
            var copy = db.ActivityRulesSet.First(r => r.Id == to);
            Fill(copy.NextActivities, Steps(db, source.NextActivities.ToList(), map));
            Fill(copy.NextTemplates, Templates(db, source.NextTemplates.ToList(), map));
        }
        foreach (var (from, to) in Fresh("DocumentRule"))
        {
            var source = db.DocumentRuleSet.First(r => r.Id == from);
            var copy = db.DocumentRuleSet.First(r => r.Id == to);
            Fill(copy.NextActivities, Steps(db, source.NextActivities.ToList(), map));
            Fill(copy.NextTemplates, Templates(db, source.NextTemplates.ToList(), map));
        }

        var roles = Originals("Role");
        foreach (var m in db.TenantMembershipSet.Where(x => x.Tenant == tenant && x.Roles.Any(r => roles.Contains(r.Id))).ToList())
            Swap(m.Roles, map, id => db.RoleSet.First(r => r.Id == id));
        var tags = Originals("Tag");
        foreach (var c in db.CompanySet.Where(x => x.Tenant == tenant && x.Tags.Any(t => tags.Contains(t.Id))).ToList())
            Swap(c.Tags, map, id => db.TagSet.First(t => t.Id == id));
        foreach (var d in db.DealSet.Where(x => x.Tenant == tenant && x.Tags.Any(t => tags.Contains(t.Id))).ToList())
            Swap(d.Tags, map, id => db.TagSet.First(t => t.Id == id));
        var territories = Originals("Territory");
        foreach (var c in db.CompanySet.Where(x => x.Tenant == tenant && x.Territories.Any(t => territories.Contains(t.Id))).ToList())
            Swap(c.Territories, map, id => db.TerritorySet.First(t => t.Id == id));
        var products = Originals("Product");
        foreach (var b in db.MailboxSet.Where(x => x.Tenant == tenant && x.Products.Any(p => products.Contains(p.Id))).ToList())
            Swap(b.Products, map, id => db.ProductSet.First(p => p.Id == id));
        var steps = Originals("DefaultActivity");
        foreach (var s in db.InquirySourceSet.Where(x => x.Tenant == tenant && x.DefaultActivities.Any(a => steps.Contains(a.Id))).ToList())
            Swap(s.DefaultActivities, map, id => db.DefaultActivitySet.First(a => a.Id == id));
        var templates = Originals("DocumentTemplate");
        foreach (var r in db.ActivityRulesSet.Where(x => x.DefaultActivity.Tenant == tenant
                     && (x.NextActivities.Any(a => steps.Contains(a.Id)) || x.NextTemplates.Any(t => templates.Contains(t.Id)))).ToList())
        {
            Swap(r.NextActivities, map, id => db.DefaultActivitySet.First(a => a.Id == id));
            Swap(r.NextTemplates, map, id => db.DocumentTemplateSet.First(t => t.Id == id));
        }
        foreach (var r in db.DocumentRuleSet.Where(x => x.DocumentTemplate.Tenant == tenant
                     && (x.NextActivities.Any(a => steps.Contains(a.Id)) || x.NextTemplates.Any(t => templates.Contains(t.Id)))).ToList())
        {
            Swap(r.NextActivities, map, id => db.DefaultActivitySet.First(a => a.Id == id));
            Swap(r.NextTemplates, map, id => db.DocumentTemplateSet.First(t => t.Id == id));
        }
        db.SaveChanges();
    }

    private static List<DefaultActivity> Steps(AppDatabase db, List<DefaultActivity> source, Dictionary<Guid, Guid> map) =>
        source.Where(a => map.ContainsKey(a.Id)).Select(a => map[a.Id]).Select(id => db.DefaultActivitySet.First(x => x.Id == id)).ToList();

    private static List<DocumentTemplate> Templates(AppDatabase db, List<DocumentTemplate> source, Dictionary<Guid, Guid> map) =>
        source.Where(t => map.ContainsKey(t.Id)).Select(t => map[t.Id]).Select(id => db.DocumentTemplateSet.First(x => x.Id == id)).ToList();

    private static void Fill<T>(ICollection<T> links, IEnumerable<T> from)
    {
        foreach (var item in from)
            if (!links.Contains(item)) links.Add(item);
    }

    private static void Swap<T>(ICollection<T> links, Dictionary<Guid, Guid> map, Func<Guid, T> load) where T : class, Jetveo.Runtime.Api.Data.IEntity
    {
        foreach (var old in links.Where(l => map.ContainsKey(l.Id)).ToList())
        {
            links.Remove(old);
            var own = load(map[old.Id]);
            if (!links.Contains(own)) links.Add(own);
        }
    }

    private static void CopyFile(IDocument from, IDocument to)
    {
        if (from == null || to == null || !from.HasAnyRevision() || to.HasAnyRevision()) return;
        try
        {
            var revision = from.GetLatestRevision();
            to.AddRevision(revision.FileName, revision.Content);
        }

        catch (Exception ex) { App.Log.Warning($"TenantSplit: a file of a shared product was not copied: {ex.Message}"); }
    }
}
