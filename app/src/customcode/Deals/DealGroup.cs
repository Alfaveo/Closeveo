namespace Closeveo;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;

public static class DealGroup
{

    public const int MaxDeals = 50;

    internal static List<Deal> Reach(Deal deal, Func<Deal, IEnumerable<Deal>> linksOf, Func<Deal, bool> allowed = null)
    {
        var result = new List<Deal>();
        if (deal == null || linksOf == null || (allowed != null && !allowed(deal)))
            return result;

        var seen = new HashSet<Guid> { deal.Id };
        var queue = new Queue<Deal>();
        result.Add(deal);
        queue.Enqueue(deal);
        while (queue.Count > 0 && result.Count < MaxDeals)
        {
            foreach (var next in linksOf(queue.Dequeue()) ?? Enumerable.Empty<Deal>())
            {
                if (next == null || !seen.Add(next.Id) || (allowed != null && !allowed(next)))
                    continue;
                result.Add(next);
                queue.Enqueue(next);
                if (result.Count >= MaxDeals)
                    break;
            }
        }
        return result;
    }

    private static readonly ConditionalWeakTable<AppDatabase, ConcurrentDictionary<string, List<Deal>>> MembersOfRequest
        = new ConditionalWeakTable<AppDatabase, ConcurrentDictionary<string, List<Deal>>>();

    private static string RequestKey(AppDatabase db, IBusinessContext ctx)
    {
        var tenantId = TenantContext.OfRequest(db, ctx)?.Id ?? Guid.Empty;
        var userId = ctx?.User?.Id ?? Guid.Empty;
        return $"{tenantId:N}:{userId:N}";
    }

    public static List<Deal> Members(AppDatabase db, IBusinessContext ctx, Deal deal)
    {
        if (db == null || deal == null || !Scope.CanViewDeal(db, ctx, deal))
            return new List<Deal>();

        var cache = MembersOfRequest.GetOrCreateValue(db);
        var key = RequestKey(db, ctx) + ":" + deal.Id.ToString("N");
        if (cache.TryGetValue(key, out var cached))
            return cached;

        var pool = Scope.DealsOfTenant(db.DealSet, db, ctx).Where(d => d.DealStage != DealStage._8MERGED);
        var list = Reach(deal, d => DealLinks.LinkedDealsOf(db, d, pool), d => Scope.CanViewDeal(db, ctx, d) && (d.Id == deal.Id || d.DealStage != DealStage._8MERGED))
            .OrderBy(d => d.DateCreated)
            .ToList();
        cache[key] = list;
        return list;
    }

    public static bool HasOthers(AppDatabase db, IBusinessContext ctx, Deal deal)
        => Members(db, ctx, deal).Count > 1;

    public static string ProcessOf(Deal deal) => ProductFamilyUtils.Root(deal?.Product)?.Name ?? "";

    public static string StageOf(AppDatabase db, Deal deal) => StageNames.Of(db, deal);

    public static string CurrencyOf(Deal deal) => ProductSettings.CurrencyCode(deal?.Product) ?? "";

    public static IQueryable<Activity> Timeline(IQueryable<Activity> set, AppDatabase db, IBusinessContext ctx, Deal deal)
    {
        var ids = Members(db, ctx, deal).Select(d => d.Id).ToList();
        if (ids.Count < 2)
            return set.Where(a => false);
        return VisibilityScope.VisibleFor(db, ctx, set.Where(a => a.Deal != null && ids.Contains(a.Deal.Id)));
    }

    public sealed class Person
    {
        public Guid Id;
        public string Name = "";
        public List<string> Roles = new List<string>();
    }

    internal static List<Person> OurPeople(IEnumerable<Deal> members, string ownerRole, string teamRole,
        Func<AppUser, bool> allowUser = null)
    {
        var people = new List<Person>();
        var deals = (members ?? Enumerable.Empty<Deal>()).Where(d => d != null).ToList();
        foreach (var d in deals)
            if (d.Owner != null && (allowUser == null || allowUser(d.Owner)))
                Put(people, d.Owner.Id, d.Owner.Name, Texts.Format(ownerRole, d.Name));
        foreach (var d in deals)
            foreach (var u in RecordTeam.Of(d).Where(u => allowUser == null || allowUser(u)))
                Put(people, u.Id, u.Name, Texts.Format(teamRole, d.Name));
        return people;
    }

    internal static List<Person> CustomerPeople(IEnumerable<Deal> members, string mainRole, string furtherRole,
        Func<Contact, bool> allowContact = null)
    {
        var people = new List<Person>();
        var deals = (members ?? Enumerable.Empty<Deal>()).Where(d => d != null).ToList();
        foreach (var d in deals)
            if (d.Contact != null && (allowContact == null || allowContact(d.Contact)))
                Put(people, d.Contact.Id, FullName(d.Contact), Texts.Format(mainRole, d.Name));
        foreach (var d in deals)
            foreach (var c in DealContacts.Of(d).Where(c => (d.Contact == null || c.Id != d.Contact.Id)
                && (allowContact == null || allowContact(c))))
                Put(people, c.Id, FullName(c), Texts.Format(furtherRole, d.Name));
        return people;
    }

    private static void Put(List<Person> people, Guid id, string name, string role)
    {
        var clean = (name ?? "").Trim();
        if (clean.Length == 0)
            return;
        var person = people.FirstOrDefault(p => p.Id == id);
        if (person == null)
            people.Add(person = new Person { Id = id, Name = clean });
        if (!person.Roles.Contains(role))
            person.Roles.Add(role);
    }

    private static string FullName(Contact contact)
    {
        var full = $"{(contact?.Name ?? "").Trim()} {(contact?.Surname ?? "").Trim()}".Trim();
        return full.Length > 0 ? full : (contact?.Email ?? "").Trim();
    }

    public static string PeopleNote(AppDatabase db, IBusinessContext ctx, Deal deal)
    {
        var members = Members(db, ctx, deal);
        if (members.Count < 2)
            return "";

        var sb = new StringBuilder();
        Section(sb, App.Translations.Deals.GroupOurPeople,
            OurPeople(members, App.Translations.Deals.GroupRoleOwner, App.Translations.Deals.GroupRoleTeam,
                u => Scope.CanUse(db, ctx, u)));
        Section(sb, App.Translations.Deals.GroupCustomerPeople,
            CustomerPeople(members, App.Translations.Deals.GroupRoleMainContact, App.Translations.Deals.GroupRoleContact,
                c => Scope.CanUse(db, ctx, c)));
        return sb.ToString().TrimEnd();
    }

    private static void Section(StringBuilder sb, string title, List<Person> people)
    {
        if (people.Count == 0)
            return;
        sb.Append("**").Append(Plain(title)).Append("**\n\n");
        foreach (var p in people)
            sb.Append("- ").Append(Plain(p.Name)).Append(" (").Append(Plain(string.Join("; ", p.Roles))).Append(")\n");
        sb.Append('\n');
    }

    internal static string Plain(string text)
    {
        var sb = new StringBuilder();
        foreach (var ch in text ?? "")
        {
            if (ch == '\r' || ch == '\n')
            {
                sb.Append(' ');
                continue;
            }
            if ("\\`*_[]<>#|".IndexOf(ch) >= 0)
                sb.Append('\\');
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static readonly ConditionalWeakTable<AppDatabase, ConcurrentDictionary<string, HashSet<Guid>>> LinkedOfRequest
        = new ConditionalWeakTable<AppDatabase, ConcurrentDictionary<string, HashSet<Guid>>>();

    public static bool IsLinked(AppDatabase db, IBusinessContext ctx, Deal deal)
    {
        if (db == null || deal == null)
            return false;
        var cache = LinkedOfRequest.GetOrCreateValue(db);
        var key = RequestKey(db, ctx);
        if (!cache.TryGetValue(key, out var ids))
        {
            ids = LinkedIds(db, ctx, out var ok);
            if (ok) cache[key] = ids;
        }
        return ids.Contains(deal.Id);
    }

    private static HashSet<Guid> LinkedIds(AppDatabase db, IBusinessContext ctx, out bool ok)
    {
        var ids = new HashSet<Guid>();
        ok = false;
        try
        {
            var mine = Scope.DealsOfTenant(db.DealSet, db, ctx).Where(d => d.DealStage != DealStage._8MERGED);
            var tenantIds = new HashSet<Guid>(mine.Select(x => x.Id).ToList());
            if (tenantIds.Count < 2)
            {
                ok = true;
                return ids;
            }
            foreach (var p in mine.Where(x => x.CreatedFromDeal != null)
                .Select(x => new { x.Id, OtherId = x.CreatedFromDeal.Id }).ToList())
            {
                if (p.OtherId != p.Id && tenantIds.Contains(p.OtherId))
                {
                    ids.Add(p.Id);
                    ids.Add(p.OtherId);
                }
            }

            foreach (var d in mine.Where(x => x.RelatedDeals.Any()).Include(x => x.RelatedDeals).AsSplitQuery().ToList())
                foreach (var other in d.RelatedDeals)
                    if (other.Id != d.Id && tenantIds.Contains(other.Id))
                    {
                        ids.Add(d.Id);
                        ids.Add(other.Id);
                    }
            ok = true;
        }
        catch (Exception ex)
        {

            App.Log.Warning($"DealGroup.IsLinked: the links between deals could not be read: {ex.Message}");
        }
        return ids;
    }
}
