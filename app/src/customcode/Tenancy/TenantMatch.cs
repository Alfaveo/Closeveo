namespace Closeveo;

using System;
using System.Linq;

public static class TenantMatch
{
    public static Tenant TenantOf(AppDatabase db) => db == null ? null : TenantConfig.AmbientTenant(db);

    public static IQueryable<Company> Companies(AppDatabase db) => Owned(db, db.CompanySet);
    public static IQueryable<Deal> Deals(AppDatabase db) => Owned(db, db.DealSet);
    public static IQueryable<InquirySource> InquirySources(AppDatabase db) => Owned(db, db.InquirySourceSet);
    public static IQueryable<Mailbox> Mailboxes(AppDatabase db) => Owned(db, db.MailboxSet);

    public static IQueryable<Activity> Activities(AppDatabase db) => Owned(db, db.ActivitySet);

    public static IQueryable<Contact> Contacts(AppDatabase db) => Owned(db, db.ContactSet);

    public static IQueryable<AppUser> Users(AppDatabase db)
    {
        var t = TenantOf(db);
        if (t == null) return db.AppUserSet.Where(x => false);
        return db.AppUserSet.Where(u => db.TenantMembershipSet.Any(m => m.User == u && m.Tenant == t && m.Active));
    }

    private static IQueryable<T> Owned<T>(AppDatabase db, IQueryable<T> set) where T : class, ITenantOwned
        => Scope.OfTenant(db, TenantOf(db), set);
}
