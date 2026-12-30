namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class TenantAdmin
{

    public static readonly (string Code, string Name)[] FamilyTenants =
    {
        ("DEMO", "Demo Workshop"),
    };

    public static bool CanSwitch(AppDatabase db, IBusinessContext ctx) => !TenantContext.IsTechnical(ctx) && TenantContext.Mine(db, ctx).Count > 0;

    public static string Switch(AppDatabase db, IBusinessContext ctx, Tenant tenant)
    {
        if (tenant == null)
            throw new BusinessException(App.Translations.Tenancy.ChooseTenantSwitch);
        if (TenantContext.IsTechnical(ctx))
            throw new BusinessException(App.Translations.Tenancy.TechnicalUserWorksTenantToken);
        if (TenantContext.Membership(db, ctx, tenant) == null || !tenant.Active)
            throw new BusinessException(Texts.Format(App.Translations.Tenancy.YouMemberAskAdministratorMembership, tenant.Name, tenant.Code));
        var me = TenantContext.AppUserOf(db, ctx) ?? throw new BusinessException(App.Translations.Tenancy.YourUserHasAppuserRow);
        me.CurrentTenant = tenant;
        db.SaveChanges();
        return Texts.Format(App.Translations.Tenancy.NowWorkIn, tenant.Name, tenant.Code);
    }

    public static string Label(AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return App.Translations.Tenancy.NoTenantNotMember;
        var role = Access.RoleCode(db, ctx);
        return $"{t.Name} ({t.Code}){(role.Length > 0 ? " · " + role : "")}";
    }

    public static bool CanOpenSettings(AppDatabase db, IBusinessContext ctx)
    {
        if (ctx?.User == null || TenantContext.IsTechnical(ctx)) return false;
        return Access.CanManageConfig(ctx, db)
            || Access.Can(ctx, db, Permission.TenantManage) || Access.Can(ctx, db, Permission.MembersManage)
            || Access.Can(ctx, db, Permission.IntegrationsManage);
    }

    public static bool ImportsInSettings(AppDatabase db, IBusinessContext ctx)
        => CanOpenSettings(db, ctx) && (Access.CanManageConfig(ctx, db) || Access.Can(ctx, db, Permission.ConfigImport));

    public static bool HasTenant(AppDatabase db, IBusinessContext ctx)
        => ctx?.User != null && (TenantContext.IsTechnical(ctx) || TenantContext.Current(db, ctx) != null);

    public static IQueryable<AppUser> UsersForMembership(IQueryable<AppUser> set, AppDatabase db, IBusinessContext ctx)
    {
        if (Operator.SeesAllTenants(db, ctx)) return set;
        var t = TenantContext.Current(db, ctx);
        if (t == null) return set.Where(u => false);
        var candidates = set.Where(u => db.TenantMembershipSet.Any(m => m.User == u && m.Tenant == t) || !db.TenantMembershipSet.Any(m => m.User == u && m.Active));

        if (!Scope.HidesVendorAdmins(db, ctx)) return candidates;
        var admins = Scope.VendorAdminIds();
        return admins.Count == 0 ? candidates : candidates.Where(u => u.Account == null || !admins.Contains(u.Account.Id));
    }

    public static IQueryable<TenantMembership> CurrentMembers(IQueryable<TenantMembership> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        return t == null ? set.Where(m => false) : Scope.PeopleMemberships(Scope.Memberships(set, db, ctx), db, ctx).Where(m => m.Tenant == t);
    }

    public static IQueryable<TenantMembership> MembersOf(IQueryable<TenantMembership> set, AppDatabase db, IBusinessContext ctx, Tenant tenant)
    {
        if (tenant == null) return set.Where(m => false);
        if (!Operator.SeesAllTenants(db, ctx) && !Access.CanOn(ctx, db, Permission.MembersManage, tenant))
            return set.Where(m => false);
        return Scope.PeopleMemberships(set.Where(m => m.Tenant == tenant), db, ctx);
    }

    public static IQueryable<ApiToken> CurrentTokens(IQueryable<ApiToken> set, AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        return t == null ? set.Where(x => false) : Scope.Tokens(set, db, ctx).Where(x => x.Tenant == t);
    }

    public static bool MenuShowsSwitcher(AppDatabase db, IBusinessContext ctx)
    {
        try { return TenantContext.Current(db, ctx) != null || Operator.Is(db, ctx); }
        catch (Exception) { return false; }
    }

    public static string MenuBadge(AppDatabase db, IBusinessContext ctx)
    {
        try { return TenantContext.Current(db, ctx)?.Code ?? ""; }
        catch (Exception) { return ""; }
    }

    public static IQueryable<TenantMembership> MyMemberships(AppDatabase db, IBusinessContext ctx)
    {
        var user = ctx.User;
        return db.TenantMembershipSet.Where(m => m.User.Account == user).OrderBy(m => m.Tenant.Code);
    }

    public static bool HasCurrent(AppDatabase db, IBusinessContext ctx) => TenantContext.Current(db, ctx) != null;

    public static string CurrentTitle(AppDatabase db, IBusinessContext ctx)
    {
        var current = TenantContext.Current(db, ctx);
        return current == null ? "" : Texts.Format(App.Translations.Tenancy.CurrentTitle, current.Name, current.Code);
    }

    public static string MembershipsText(AppDatabase db, IBusinessContext ctx)
    {
        if (TenantContext.Current(db, ctx) == null) return "";
        var count = TenantContext.Mine(db, ctx).Count;
        return count <= 1 ? App.Translations.Tenancy.MemberOfOne : Texts.Format(App.Translations.Tenancy.MemberOfMany, count);
    }

    public static string CurrentBadge(AppDatabase db, IBusinessContext ctx, TenantMembership m)
        => m?.Tenant != null && TenantContext.Current(db, ctx)?.Id == m.Tenant.Id ? "✓ " + App.Translations.Tenancy.Current : "";

    public static string Heading(AppDatabase db, IBusinessContext ctx)
    {
        var current = TenantContext.Current(db, ctx);
        return Heading(current?.Name, current?.Code);
    }

    public static string RoleLine(AppDatabase db, IBusinessContext ctx)
        => RoleLine(TenantContext.Current(db, ctx) == null ? null : Access.RoleCode(db, ctx));

    public static string MembershipTenant(AppDatabase db, IBusinessContext ctx, TenantMembership m)
        => MembershipTenant(m.Tenant?.Name, m.Tenant?.Code, m.Tenant != null && TenantContext.Current(db, ctx)?.Id == m.Tenant.Id);

    internal static string Heading(string name, string code)
        => name == null && code == null ? App.Translations.Tenancy.HeadingNotMember : (string.IsNullOrWhiteSpace(name) ? code : name);

    internal static string RoleLine(string role)
        => role == null
            ? App.Translations.Tenancy.RoleLineNone
            : Texts.Format(App.Translations.Tenancy.RoleLine, role);

    internal static string MembershipTenant(string name, string code, bool current)
        => $"{name} ({code})" + (current ? " - " + App.Translations.Tenancy.Current : "");

    public static string IssueToken(AppDatabase db, IBusinessContext ctx, Tenant tenant, ApiTokenType type, string name)
    {
        tenant ??= TenantContext.RequireCurrent(db, ctx);
        Access.RequireOn(ctx, db, Permission.IntegrationsManage, tenant);
        var token = ApiAuth.Issue(db, tenant, type ?? ApiTokenType.PARTNER, name);
        return Texts.Format(App.Translations.Tenancy.TokenIssued, tenant.Code, token);
    }

    public static string RevokeToken(AppDatabase db, IBusinessContext ctx, ApiToken token)
    {
        if (token == null) throw new BusinessException(App.Translations.Tenancy.ThereTokenRevoke);
        Access.RequireOn(ctx, db, Permission.IntegrationsManage, token.Tenant);
        ApiAuth.Revoke(db, token);
        return Texts.Format(App.Translations.Tenancy.TokenRevoked, token.Prefix, token.Tenant?.Code);
    }

    public static TenantMembership SetMembership(AppDatabase db, AppUser user, Tenant tenant, TenantRole role, bool active = true)
    {
        if (user == null || tenant == null)
            throw new BusinessException(App.Translations.Tenancy.MembershipNeedsUserTenant);
        var userId = user.Id;
        var tenantId = tenant.Id;
        var m = db.TenantMembershipSet.FirstOrDefault(x => x.User.Id == userId && x.Tenant.Id == tenantId);
        if (m == null)
            m = db.TenantMembershipSet.Add(new TenantMembership { User = user, Tenant = tenant, Role = role ?? TenantRole.MEMBER, Active = active, Note = "" });
        else
        {
            m.Role = role ?? m.Role ?? TenantRole.MEMBER;
            m.Active = active;
        }
        if (user.CurrentTenant == null && active)
            user.CurrentTenant = tenant;
        db.SaveChanges();
        return m;
    }

    public static bool IsUnique(AppDatabase db, TenantMembership membership)
    {
        if (membership?.User == null || membership.Tenant == null) return true;
        var id = membership.Id;
        var userId = membership.User.Id;
        var tenantId = membership.Tenant.Id;
        return !db.TenantMembershipSet.Any(m => m.Id != id && m.User.Id == userId && m.Tenant.Id == tenantId);
    }

    public static bool KeepsTenant(AppDatabase db, TenantMembership membership)
    {
        if (membership?.Tenant == null) return false;
        var id = membership.Id;
        var tenantId = membership.Tenant.Id;
        return db.TenantMembershipSet.Any(m => m.Id == id && m.Tenant.Id == tenantId);
    }

    public static bool KeepsUser(AppDatabase db, TenantMembership membership)
    {
        if (membership?.User == null) return false;
        var id = membership.Id;
        var userId = membership.User.Id;
        return db.TenantMembershipSet.Any(m => m.Id == id && m.User.Id == userId);
    }

    public static bool KeepsAnOwner(AppDatabase db, TenantMembership membership, bool removed)
    {
        if (membership == null) return true;
        var id = membership.Id;
        var owner = TenantRole.OWNER;
        if (!db.TenantMembershipSet.Any(m => m.Id == id && m.Active && m.Role == owner))
            return true;
        if (!removed && membership.Active && membership.Role?.Code == Access.RoleOwner)
            return true;
        var tenantId = db.TenantMembershipSet.Where(m => m.Id == id).Select(m => m.Tenant.Id).FirstOrDefault();
        return db.TenantMembershipSet.Any(m => m.Id != id && m.Tenant.Id == tenantId && m.Active && m.Role == owner);
    }

    public static bool CanGrantOwner(AppDatabase db, IBusinessContext ctx, Tenant tenant)
    {
        if (TenantContext.IsTechnical(ctx) || Operator.SeesAllTenants(db, ctx))
            return true;
        return TenantContext.Membership(db, ctx, tenant)?.Role?.Code == Access.RoleOwner;
    }

    public static bool CanGiveTenantRole(AppDatabase db, IBusinessContext ctx, Tenant tenant, TenantRole role)
    {
        if (role?.Code == Access.RoleOwner)
            return CanGrantOwner(db, ctx, tenant);
        if (role?.Code == Access.RoleAdmin)
            return TenantContext.IsTechnical(ctx) || Operator.SeesAllTenants(db, ctx) || Access.CanOn(ctx, db, Permission.TenantManage, tenant);
        return true;
    }

    public static IEnumerable<TenantRole> GrantableRoles(AppDatabase db, IBusinessContext ctx, Tenant tenant)
    {
        var target = tenant ?? TenantContext.Current(db, ctx);
        return TenantRole.AllEntries.ToList().Where(r => CanGiveTenantRole(db, ctx, target, r));
    }

    public static bool CanSaveMembership(AppDatabase db, IBusinessContext ctx, TenantMembership membership)
    {
        if (membership == null) return true;
        if (TenantContext.IsTechnical(ctx)) return true;
        if (!CanGiveTenantRole(db, ctx, membership.Tenant, membership.Role))
            return false;
        var id = membership.Id;
        var owner = TenantRole.OWNER;
        var admin = TenantRole.ADMIN;
        var storedTenant = db.TenantMembershipSet.Where(m => m.Id == id).Select(m => m.Tenant).FirstOrDefault();
        if (storedTenant != null)
        {
            if (db.TenantMembershipSet.Any(m => m.Id == id && m.Role == owner) && !CanGiveTenantRole(db, ctx, storedTenant, owner))
                return false;
            if (db.TenantMembershipSet.Any(m => m.Id == id && m.Role == admin) && !CanGiveTenantRole(db, ctx, storedTenant, admin))
                return false;
        }
        return true;
    }

    public static TenantRole AutomaticRole(BusinessUser account)
    {
        if (account == null) return TenantRole.MEMBER;
        var full = App.Security.Users.FirstOrDefault(u => u.Id == account.Id) ?? account;
        return full.HasClaim(App.Security.Claims.SuperAdmin) ? TenantRole.OWNER : TenantRole.MEMBER;
    }

    public static int JoinSingleTenant(AppDatabase db)
    {
        if (App.Features.SelfRegistration.IsEnabled || db.TenantSet.Any(t => t.Code.StartsWith("SUB_"))) return 0;
        var tenants = db.TenantSet.Where(t => t.Active).ToList();
        if (tenants.Count != 1)
            return 0;
        var tenant = tenants[0];
        var tenantId = tenant.Id;
        var added = 0;
        foreach (var user in db.AppUserSet.ToList())
        {
            var userId = user.Id;
            if (db.TenantMembershipSet.Any(m => m.User.Id == userId && m.Tenant.Id == tenantId))
                continue;
            db.TenantMembershipSet.Add(new TenantMembership { User = user, Tenant = tenant, Role = AutomaticRole(user.Account), Active = true, Note = App.Translations.Tenancy.MembershipAutomatic });
            if (user.CurrentTenant == null) user.CurrentTenant = tenant;
            added++;
        }
        if (added > 0) db.SaveChanges();
        return added;
    }

    public sealed class Report
    {
        public List<string> Lines = new List<string>();
        public void Add(string line) => Lines.Add(line);
        public override string ToString() => Lines.Count == 0 ? App.Translations.Tenancy.NothingToDo : string.Join("\n", Lines);
    }

    public static Report SeedTenants(AppDatabase db, IEnumerable<(string Code, string Name)> tenants = null)
    {
        var report = new Report();
        foreach (var (code, name) in tenants ?? FamilyTenants)
        {
            var t = UpsertTenant(db, code, name, out var created);
            if (created) report.Add($"tenant {t.Code} created");
        }
        db.SaveChanges();
        return report;
    }

    private static readonly object OperatorCreation = new();

    internal static bool InitializeOperator(AppDatabase db, IBusinessContext ctx)
    {
        const string code = "OPERATOR";
        if (!App.Features.InitializeOperator.IsEnabled || !App.Features.SelfRegistration.IsEnabled ||
            ctx?.User?.Id != App.Security.TechnicalUsers.System.Id || InstanceConfig.OperatorTenantCode != code)
            return false;

        lock (OperatorCreation)
        {
            if (TenantContext.NoTenantYet(db) || db.TenantSet.Any(t => t.Code.Trim().ToUpper() == code))
                return false;

            db.TenantSet.Add(NewTenant(code, "Closeveo Operator"));
            db.SaveChanges();
            App.Log.Info("HourlyAgent: created OPERATOR without memberships.");
            return true;
        }
    }

    public static Tenant UpsertTenant(AppDatabase db, string code, string name, out bool created)
    {
        code = (code ?? "").Trim().ToUpperInvariant();
        if (code.Length == 0) throw new BusinessException(App.Translations.Tenancy.TenantNeedsCode);
        var t = db.TenantSet.FirstOrDefault(x => x.Code == code);
        created = t == null;
        if (t == null)
            t = db.TenantSet.Add(NewTenant(code, string.IsNullOrWhiteSpace(name) ? code : name.Trim()));
        else if (!string.IsNullOrWhiteSpace(name))
            t.Name = name.Trim();
        return t;
    }

    public static (int Roles, int Prompts) CopyDefaults(AppDatabase db, Tenant source, Tenant target)
    {
        if (source == null || target == null || source.Id == target.Id) return (0, 0);
        var roles = 0;
        var have = db.RoleSet.Where(r => r.Tenant == target).Select(r => r.Code).ToList();
        foreach (var role in db.RoleSet.Where(r => r.Tenant == source).ToList())
        {
            if (have.Contains(role.Code, StringComparer.OrdinalIgnoreCase)) continue;

            var id = db.RoleSet.Add(new Role { Code = role.Code, Name = role.Name, Tenant = target }).Id;
            db.SaveChanges();
            var copy = db.RoleSet.First(r => r.Id == id);
            foreach (var permission in role.Permissions.ToList())
                copy.Permissions.Add(permission);
            db.SaveChanges();
            roles++;
        }
        var prompts = 0;
        var own = db.PromptSettingSet.Where(p => p.Tenant == target && p.Product == null).ToList();
        foreach (var p in db.PromptSettingSet.Where(p => p.Tenant == source && p.Product == null && !p.Archived).ToList())
        {
            if (own.Any(x => string.Equals(x.Name, p.Name, StringComparison.OrdinalIgnoreCase)
                    || (p.DefaultPromptFor != null && x.DefaultPromptFor?.Id == p.DefaultPromptFor.Id && !x.Archived))) continue;
            db.PromptSettingSet.Add(new PromptSetting
            {
                Tenant = target,
                Name = p.Name,
                Prompt = p.Prompt,
                Archived = p.Archived,
                DefaultPromptFor = p.DefaultPromptFor,
                AIModel = p.AIModel,
            });
            prompts++;
        }
        db.SaveChanges();
        return (roles, prompts);
    }

    private static Tenant NewTenant(string code, string name) => new Tenant
    {
        Code = code,
        Name = name,
        Active = true,
        IdentificationNumber = "",
        VatIdentificationNumber = "",
        Street = "",
        City = "",
        PostalCode = "",
        Country = "",
        BankAccount = "",
        DefaultLanguage = "",
        DefaultCurrency = "",
    };

}

public static class TenantStamp
{
    public static Tenant ForCompany(Company company, AppDatabase db, IBusinessContext ctx)
        => company?.Tenant ?? TenantContext.ForNew(db, ctx);

    public static Tenant ForDeal(Deal deal, AppDatabase db, IBusinessContext ctx)
        => deal?.Tenant ?? deal?.CreatedFromDeal?.Tenant ?? deal?.Company?.Tenant
           ?? deal?.InquirySource?.Tenant ?? deal?.Product?.Tenant ?? TenantContext.ForNew(db, ctx);

    public static Tenant ForActivity(Activity activity, AppDatabase db, IBusinessContext ctx)
        => activity?.Tenant ?? activity?.Deal?.Tenant ?? TenantContext.ForNew(db, ctx);

    public static Tenant ForErpTarget(ErpTarget target, AppDatabase db, IBusinessContext ctx)
        => target?.Tenant ?? TenantContext.ForNew(db, ctx);

    public static Tenant ForErpLink(ErpLink link, AppDatabase db, IBusinessContext ctx)
        => link?.Tenant ?? link?.Deal?.Tenant ?? link?.Company?.Tenant ?? TenantContext.ForNew(db, ctx);

    public static Tenant ForProduct(Product product, AppDatabase db, IBusinessContext ctx)
        => product?.Tenant ?? product?.ParentProduct?.Tenant ?? TenantContext.ForNew(db, ctx);

    public static Tenant ForContact(Contact contact, AppDatabase db, IBusinessContext ctx)
        => contact?.Tenant ?? contact?.Company?.Tenant ?? TenantContext.ForNew(db, ctx);

    public static Tenant ForDocument(GeneratedDocument document, AppDatabase db, IBusinessContext ctx)
        => document?.Tenant ?? document?.Deal?.Tenant ?? ActivityTenant(document?.SourceActivity) ?? ActivityTenant(document?.Activity) ?? document?.Product?.Tenant ?? TenantContext.ForNew(db, ctx);

    public static Tenant ForAttachment(Attachment attachment, AppDatabase db, IBusinessContext ctx)
        => attachment?.Tenant ?? attachment?.Deal?.Tenant ?? ActivityTenant(attachment?.Activity) ?? TenantContext.ForNew(db, ctx);

    public static Tenant ForTextChat(TextChat chat, AppDatabase db, IBusinessContext ctx)
        => chat?.Tenant ?? ActivityTenant(chat?.Activity) ?? chat?.Document?.Tenant ?? chat?.Document?.Deal?.Tenant ?? TenantContext.ForNew(db, ctx);

    public static Tenant ForConfiguration(Product product, AppDatabase db, IBusinessContext ctx)
        => product?.Tenant ?? TenantContext.ForNew(db, ctx);

    private static Tenant ActivityTenant(Activity a) => a == null ? null : a.Deal?.Tenant ?? a.Tenant;

    public static DateTime CreatedAt(object row, AppDatabase db, IBusinessContext ctx)
    {
        if (row is ITenantOwned record && db != null)
        {
            try
            {
                if (record.Tenant == null)
                {
                    var tenant = For(record, db, ctx);
                    if (tenant != null) record.Tenant = tenant;
                }
            }
            catch (Exception ex)
            {
                App.Log.Warning($"TenantStamp: could not find the tenant of a new {row.GetType().Name}: {ex.Message}");
            }
        }
        return DateTime.Now;
    }

    private static Tenant OfInstance(AppDatabase db) => Operator.TenantOf(db);

    public static Tenant For(ITenantOwned record, AppDatabase db, IBusinessContext ctx)
    {
        switch (record)
        {
            case Company x: return ForCompany(x, db, ctx);
            case Deal x: return ForDeal(x, db, ctx);
            case Activity x: return ForActivity(x, db, ctx);
            case ErpLink x: return ForErpLink(x, db, ctx);
            case Product x: return ForProduct(x, db, ctx);
            case Contact x: return ForContact(x, db, ctx);
            case GeneratedDocument x: return ForDocument(x, db, ctx);
            case Attachment x: return ForAttachment(x, db, ctx);
            case TextChat x: return ForTextChat(x, db, ctx);
            case DefaultActivity x: return ForConfiguration(x.Product, db, ctx);
            case InquirySource x: return ForConfiguration(x.Product, db, ctx);
            case DealSetting x: return ForConfiguration(x.Product, db, ctx);
            case PromptSetting x: return ForConfiguration(x.Product, db, ctx);
            case DocumentTemplate x: return ForConfiguration(x.Product, db, ctx);
            case SalesTarget x: return ForConfiguration(x.Product, db, ctx);
            case ProductChat x: return ForConfiguration(x.Product, db, ctx);
            case StageCriterion x: return ForConfiguration(x.Product, db, ctx);
            case DealCriterion x: return x.Deal?.Tenant ?? TenantContext.ForNew(db, ctx);
            case InquiryImportJob x: return x.InquirySource?.Tenant ?? TenantContext.ForNew(db, ctx);
            case Machine x: return x.Partner?.Tenant ?? x.EndCustomer?.Tenant ?? x.SaleDeal?.Tenant ?? TenantContext.ForNew(db, ctx);
            case SalesOrder x: return x.Deal?.Tenant ?? TenantContext.ForNew(db, ctx);
            case OrderReading x: return x.Deal?.Tenant ?? TenantContext.ForNew(db, ctx);
            case Establishment x: return x.Company?.Tenant ?? TenantContext.ForNew(db, ctx);
            case Mailbox x: return x.Owner?.HomeTenant ?? TenantContext.ForNew(db, ctx);
            case ResearchReport x: return x.Company?.Tenant ?? x.Analysis?.Product?.Tenant ?? TenantContext.ForNew(db, ctx);
            case EngineRun x: return ActivityTenant(x.Activity) ?? x.Document?.Tenant ?? TenantContext.ForNew(db, ctx) ?? OfInstance(db);
            case MailQueue x: return ActivityTenant(x.Activity) ?? TenantContext.ForNew(db, ctx) ?? OfInstance(db);
            case WebhookHistory x: return ActivityTenant(x.ParsedActivity) ?? TenantContext.ForNew(db, ctx) ?? OfInstance(db);
            case AILog: return TenantContext.ForNew(db, ctx) ?? OfInstance(db);
            case AiUsage x: return x.Deal?.Tenant ?? ActivityTenant(x.Activity) ?? x.Document?.Tenant ?? TenantContext.ForNew(db, ctx) ?? x.Product?.Tenant ?? OfInstance(db);
            case MeetingType x: return x.Product?.Tenant ?? x.User?.HomeTenant ?? TenantContext.ForNew(db, ctx);
            case Booking x: return x.MeetingType?.Tenant ?? x.Product?.Tenant ?? TenantContext.ForNew(db, ctx);

            default: return TenantContext.ForNew(db, ctx);
        }
    }

    public static bool Align(AppDatabase db, Activity activity)
    {
        try
        {
            if (activity == null) return false;
            var wanted = activity.Deal?.Tenant;
            if (wanted == null || (activity.Tenant != null && activity.Tenant.Id == wanted.Id)) return false;
            activity.Tenant = wanted;
            db.SaveChangesWithoutEventPropagation();
            return true;
        }
        catch (Exception ex)
        {
            App.Log.Warning($"TenantStamp: could not align the tenant of activity '{activity?.Name}': {ex.Message}");
            return false;
        }
    }
}
