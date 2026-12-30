namespace Closeveo;

public static class UserUtils
{

    public static int GenerateAppUsers(AppDatabase db)
    {
        var appUserSet = db.AppUserSet.ToList();
        var activeUsers = App.Security.Users.Where(x => x.IsActive);
        var added = 0;

        foreach (var usr in activeUsers)
        {
            if (!appUserSet.Any(x => x.Account == usr))
            {
                db.AppUserSet.Add(new AppUser()
                {
                    Account = usr,
                    Name = usr.Name,
                    Email = usr.Email,
                    MicrosoftEmail = usr.Email,
                });
                added++;
            }
        }

        if (added > 0) db.SaveChanges();
        TenantAdmin.JoinSingleTenant(db);

        TenantInvites.JoinPending(db);
        return added;
    }

    public static InquirySource GetOrCreateInquirySource(AppDatabase db, string source)
    {
        var name = string.IsNullOrWhiteSpace(source) ? "Unknown" : source.Trim();

        var candidates = TenantMatch.InquirySources(db).Where(s => s.Name == name && !s.Archived).ToArray();

        var setting = candidates.FirstOrDefault(s => s.Product != null && s.DefaultUser != null)
            ?? candidates.FirstOrDefault(s => s.Product != null)
            ?? candidates.FirstOrDefault();

        if (setting == null)
        {
            setting = db.InquirySourceSet.Add(new InquirySource { Name = name, Tenant = TenantMatch.TenantOf(db) });
            db.SaveChanges();
        }

        return setting;
    }

    public static AppUser ResolveDealOwner(AppDatabase db, Activity activity = null, AppUser current = null)
    {
        var owner = ActivityUtils.SafeAssignedTo(activity)
            ?? activity?.Deal?.Owner
            ?? current;

        if (owner == null && db != null)
        {

            var tenant = activity?.Deal?.Tenant ?? activity?.Tenant ?? TenantMatch.TenantOf(db);
            if (tenant != null)
                owner = db.TenantMembershipSet
                    .Where(m => m.Tenant == tenant && m.Active && (m.Role == TenantRole.OWNER || m.Role == TenantRole.ADMIN))
                    .Select(m => m.User).OrderBy(u => u.Name).FirstOrDefault();
            owner ??= TenantMatch.Users(db).OrderBy(u => u.Name).FirstOrDefault();
            if (owner != null)
                App.Log.Warning($"ResolveDealOwner: no owner could be derived for activity '{activity?.Name ?? "-"}', "
                    + $"falling back to the first user, {owner.Name}.");
        }

        return owner;
    }

    public static AppUser OwnerOrAdministrator(AppDatabase db, Deal deal)
    {
        if (deal?.Owner != null || deal?.Tenant == null)
            return deal?.Owner;
        using var run = TenantRun.Enter(deal.Tenant);
        return ResolveDealOwner(db);
    }

    public static string MyProfileLinkHtml(AppDatabase db, Jetveo.Runtime.Api.Data.IBusinessContext ctx)
    {
        var me = CurrentAppUser(db, ctx?.User);
        if (me == null) return "";
        var url = App.Urls.Pages.User_detail.Generate(me);
        return $"<a href=\"{System.Net.WebUtility.HtmlEncode(url)}\" style=\"text-decoration:underline\">{System.Net.WebUtility.HtmlEncode(App.Translations.Calendar.MyProfile)}</a>"
            + $" <span style=\"opacity:.7\">- {System.Net.WebUtility.HtmlEncode(App.Translations.Calendar.MyProfileHint)}</span>";
    }

    public static AppUser CurrentAppUser(AppDatabase db, BusinessUser account)
    {
        if (db == null || account == null)
            return null;
        try { return db.AppUserSet.FirstOrDefault(u => u.Account == account); }
        catch (Exception ex)
        {
            App.Log.Debug($"CurrentAppUser: could not resolve the current user ({ex.Message}).");
            return null;
        }
    }

}
