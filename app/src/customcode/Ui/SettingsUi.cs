namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class SettingsUi
{

    public static string WorkingDaysLine(AppUser user)
    {
        var off = new HashSet<long>();
        try { foreach (var d in user?.DaysOff ?? new List<Weekday>()) off.Add(d.IsoNumber); } catch (Exception) { }
        var days = Weekday.AllEntries.ToList().OrderBy(d => d.IsoNumber).Where(d => !off.Contains(d.IsoNumber)).Select(d => d.Name).ToList();
        if (days.Count == 0) return App.Translations.SettingsUi.WorkNoDay;
        return Texts.Format(App.Translations.SettingsUi.WorkDays, days.Count == 7 ? App.Translations.SettingsUi.EveryDay : string.Join(", ", days));
    }

    public static string CallingHoursLine(AppUser user)
    {
        var from = user?.CallingHoursFrom ?? 0;
        var to = user?.CallingHoursTo ?? 0;
        return from == 0 && to == 0 ? App.Translations.SettingsUi.CallsAnyTime : Texts.Format(App.Translations.SettingsUi.CallsBetween, from, to);
    }

    private static string Join(params string[] parts)
        => string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()));

    private static string Date(DateTime? date) => date.HasValue ? date.Value.ToShortDateString() : "";

    private static string DateTime(DateTime? date)
        => date.HasValue ? date.Value.ToShortDateString() + " " + date.Value.ToShortTimeString() : "";

    private static string F(string pattern, params object[] args) => Texts.Format(pattern, args);

    private static string Opt(string pattern, string value)
        => string.IsNullOrWhiteSpace(value) ? "" : F(pattern, value);

    private static TenantMembership CurrentMembership(AppDatabase db, IBusinessContext ctx, AppUser user)
    {
        if (db == null || user == null) return null;
        var tenant = TenantContext.Current(db, ctx);
        if (tenant == null) return null;
        var tenantId = tenant.Id;
        var userId = user.Id;
        return db.TenantMembershipSet.FirstOrDefault(m => m.Active && m.Tenant.Id == tenantId && m.User.Id == userId);
    }

    public static string TenantLine(AppDatabase db, IBusinessContext ctx)
    {
        var t = TenantContext.Current(db, ctx);
        if (t == null) return App.Translations.Tenancy.NoTenantNotMember;
        var membership = TenantContext.Membership(db, ctx, t);
        return Join(t.Name, t.Code, Opt(App.Translations.SettingsUi.RoleOf, membership?.Role?.Name));
    }

    public static string TenantSubtitle(Tenant tenant)
        => tenant == null ? "" : Join(App.Translations.Tenancy.TenantSubtitle, tenant.Code,
            Opt(App.Translations.SettingsUi.Ico, tenant.IdentificationNumber),
            tenant.Active ? "" : App.Translations.SettingsUi.Inactive);

    public static string UserSubtitle(AppDatabase db, IBusinessContext ctx, AppUser user)
    {
        if (user == null) return "";
        return Join(
            user.Email,
            CurrentMembership(db, ctx, user)?.Role?.Name,
            Opt(App.Translations.SettingsUi.Account, user.Account?.Name),
            Opt(App.Translations.SettingsUi.Since, Date(user.DateCreated)));
    }

    public static string MyProfileSubtitle(AppDatabase db, IBusinessContext ctx, AppUser user)
    {
        if (user == null) return "";
        var tenant = TenantContext.Current(db, ctx);
        return Join(user.Email, tenant?.Name, tenant == null ? "" : TenantContext.Membership(db, ctx, tenant)?.Role?.Name);
    }

    public static bool SeesOwnSecrets(AppDatabase db, IBusinessContext ctx, AppUser user)
        => user != null && ctx?.User != null && (user.Account?.Id == ctx.User.Id || Operator.IsDeveloper(db, ctx));

    public static string RoleSubtitle(Role role)
        => role == null ? "" : Join(role.Code, role.Tenant?.Name ?? App.Translations.SettingsUi.SharedRole);

    public static string MembershipSubtitle(TenantMembership m)
        => m == null ? "" : Join(m.Tenant?.Name, m.Role?.Name,
            m.Active ? App.Translations.SettingsUi.Active : App.Translations.SettingsUi.Inactive,
            Opt(App.Translations.SettingsUi.ExpiresOn, Date(m.ExpiresAt)));

    public static string IntegrationSubtitle(TenantModule i)
        => i == null ? "" : Join(i.Tenant?.Name, i.RemoteTenantCode,
            i.Enabled ? App.Translations.SettingsUi.On : App.Translations.SettingsUi.Off);

    public static string ApiTokenSubtitle(ApiToken t)
    {
        if (t == null) return "";
        return Join(
            t.Type?.Name,
            string.IsNullOrWhiteSpace(t.Prefix) ? "" : t.Prefix + "…",
            t.Tenant?.Name,
            t.Active
                ? (t.LastUsedAt.HasValue ? F(App.Translations.SettingsUi.LastUsed, DateTime(t.LastUsedAt)) : App.Translations.SettingsUi.NeverUsed)
                : (t.RevokedAt.HasValue ? F(App.Translations.SettingsUi.RevokedOn, Date(t.RevokedAt)) : App.Translations.SettingsUi.Revoked));
    }

    public static string InquirySourceSubtitle(AppDatabase db, IBusinessContext ctx, InquirySource s)
    {
        if (s == null) return "";
        var id = s.Id;
        var count = db == null ? 0 : Scope.Deals(db, ctx).Count(d => d.InquirySource != null && d.InquirySource.Id == id);
        return Join(
            s.Product?.Name,
            Opt(App.Translations.SettingsUi.OwnerOf, s.DefaultUser?.Name),
            F(App.Translations.SettingsUi.InquiryCount, count),
            s.Archived ? App.Translations.SettingsUi.Archived : "");
    }

    public static string DealSettingSubtitle(DealSetting s)
        => s == null ? "" : Join(s.Product?.Name, Opt(App.Translations.SettingsUi.StageOf, s.DealStage?.Name),
            s.Archived ? App.Translations.SettingsUi.Archived : "");

    public static string PromptSubtitle(PromptSetting p)
        => p == null ? "" : Join(
            p.AIModel?.Name,
            p.DefaultPromptFor == null || p.DefaultPromptFor == DefaultPromptFor.NONE ? "" : F(App.Translations.SettingsUi.DefaultFor, p.DefaultPromptFor.Name),
            p.Product?.Name,
            p.Archived ? App.Translations.SettingsUi.Archived : "");

    public static string AiModelSubtitle(AIModel m)
        => m == null ? "" : Join(m.Model, Opt(App.Translations.SettingsUi.BackupOf, m.BackupModel?.Name));

    public static string AiLogSubtitle(AILog l)
        => l == null ? "" : Join(l.Name, DateTime(l.DateCreated), l.Tenant?.Name);

    public static string AiUsageSubtitle(AiUsage u)
        => u == null ? "" : Join(
            u.Model,
            DateTime(u.DateCreated),
            u.CostKnown ? u.CostUsd.ToString("0.####") + " USD" : "",
            u.AppUser?.Name,
            u.Tenant?.Name,
            u.Failed ? App.Translations.SettingsUi.Failed : "");

    public static string AiUsageTitle(AiUsage u)
        => u == null ? "" : (string.IsNullOrWhiteSpace(u.Operation) ? u.Name : u.Operation);

    public static string AnalysisSubtitle(ProcessAnalysis a)
        => a == null ? "" : Join(
            a.Product?.Name,
            a.Status?.Name,
            a.Autopilot ? App.Translations.SettingsUi.Autopilot : "",
            a.ApprovedBy == null ? "" : F(App.Translations.SettingsUi.ApprovedBy, a.ApprovedBy.Name, Date(a.ApprovedAt)));

    public static string ProposalStatus(string status)
    {
        switch (status)
        {
            case ConfigProposalUtils.StatusPreview: return App.Translations.SettingsUi.ProposalPreview;
            case ConfigProposalUtils.StatusApplied: return App.Translations.SettingsUi.ProposalApplied;
            case ConfigProposalUtils.StatusRejected: return App.Translations.SettingsUi.ProposalRejected;
            case ConfigProposalUtils.StatusStale: return App.Translations.SettingsUi.ProposalStale;
            case ConfigProposalUtils.StatusFailed: return App.Translations.SettingsUi.ProposalFailed;
            default: return status ?? "";
        }
    }

    public static string ProposalSubtitle(ConfigProposal p)
        => p == null ? "" : Join(
            p.Product?.Name,
            ProposalStatus(p.Status),
            p.DecidedBy == null ? "" : F(App.Translations.SettingsUi.DecidedBy, p.DecidedBy.Name, Date(p.DecidedAt)));

    public static string VersionTitle(ConfigurationVersion v)
        => v == null ? "" : F(App.Translations.SettingsUi.VersionTitle, v.Number);

    public static string VersionSubtitle(ConfigurationVersion v)
        => v == null ? "" : Join(v.Product?.Name, Date(v.DateCreated), Opt(App.Translations.SettingsUi.SourceOf, v.Source));

    public static string ErpTargetSubtitle(ErpTarget t)
        => t == null ? "" : Join(t.Code, Opt(App.Translations.SettingsUi.AdapterOf, t.Adapter), t.Tenant?.Name,
            t.Enabled ? App.Translations.SettingsUi.On : App.Translations.SettingsUi.Off);

    public static string ErpLinkTitle(ErpLink l)
        => l == null ? "" : (!string.IsNullOrWhiteSpace(l.ErpNumber) ? l.ErpNumber : (!string.IsNullOrWhiteSpace(l.ErpId) ? l.ErpId : l.LocalId ?? ""));

    public static string ErpLinkSubtitle(ErpLink l)
        => l == null ? "" : Join(l.ErpSystem, l.Kind, l.State, Opt(App.Translations.SettingsUi.SyncedOn, DateTime(l.SyncedAt)));

    public static string WebhookSubtitle(WebhookHistory h)
        => h == null ? "" : Join(h.Source, h.EventType, F(App.Translations.SettingsUi.ReceivedOn, DateTime(h.ReceivedAt)), h.State);

    public static string OutlookSubtitle(OutlookSubscription s)
        => s == null ? "" : Join(
            s.Status?.Name,
            F(App.Translations.SettingsUi.ValidUntil, DateTime(s.ExpiresAt)),
            Opt(App.Translations.SettingsUi.RenewedOn, DateTime(s.LastRenewedAt)),
            s.RenewalFailureCount > 0 ? F(App.Translations.SettingsUi.RenewalFailures, s.RenewalFailureCount) : "");

    public static string OutlookTitle(OutlookSubscription s)
        => s == null ? "" : (string.IsNullOrWhiteSpace(s.UserEmail) ? s.Name : s.UserEmail);
}
