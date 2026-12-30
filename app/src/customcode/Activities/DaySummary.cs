namespace Closeveo;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

public static class DaySummary
{

    public const int MaxRows = 25;

    public static readonly TimeSpan MorningAt = new TimeSpan(5, 0, 0);

    private static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);

    private static readonly TimeSpan MorningBudget = TimeSpan.FromMinutes(3);

    internal const string Contract = @"OUTPUT FORMAT - STRICT: two or three short sentences of plain text in the language of the user named
below (no list, no heading, no Markdown, no greeting): what matters most today, what is overdue or stuck, and one concrete
next step with the name of the deal or activity. Use only the rows below; never invent a name, a time or a number.";

    internal static Func<string, string, string> GenerateOverride = null;

    private static readonly ConcurrentDictionary<Guid, bool> InFlight = new ConcurrentDictionary<Guid, bool>();

    public static string Input(WorkQueueUtils.QueueModel m, string language, DateTime now)
    {
        var sb = new StringBuilder();
        sb.Append("USER: ").Append(m?.UserName ?? "").Append('\n');
        sb.Append("LANGUAGE: ").Append(string.IsNullOrWhiteSpace(language) ? "en" : language).Append('\n');
        sb.Append("NOW: ").Append(now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append('\n');
        if (m == null) return sb.ToString();
        sb.Append("OVERDUE: ").Append(m.Overdue).Append(", TODAY: ").Append(m.CountOf(WorkQueueUtils.Section.Today))
          .Append(", DONE TODAY: ").Append(m.DoneToday).Append(", AI WORKING: ").Append(m.AiWorking)
          .Append(", STUCK: ").Append(m.Items.Count(i => i.Stuck)).Append('\n');
        sb.Append("ROWS (section | kind | time | title | context | reason):\n");
        foreach (var i in m.Items.Where(i => i.Section != WorkQueueUtils.Section.Waiting || i.Stuck).Take(MaxRows))
            sb.Append("- ").Append(i.Section).Append(" | ").Append(i.Kind).Append(" | ")
              .Append(i.PlannedTo.HasValue ? i.PlannedTo.Value.ToString(i.AllDay ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "-")
              .Append(" | ").Append(Clean(i.Title)).Append(" | ").Append(Clean(i.Context)).Append(" | ").Append(Clean(i.Reason))
              .Append(i.Overdue ? " | OVERDUE" : "").Append(i.Stuck ? " | STUCK" : "").Append('\n');
        return sb.ToString();
    }

    private static string Clean(string s) => (s ?? "").Replace('\n', ' ').Replace('|', '/').Trim();

    public static string Tidy(string answer)
    {
        if (string.IsNullOrWhiteSpace(answer)) return null;
        var t = answer.Replace("\r", " ").Replace("\n", " ").Replace("**", "").Replace("`", "").Replace("#", "").Trim();
        while (t.Contains("  ")) t = t.Replace("  ", " ");
        if (t.Length > 600) t = t.Substring(0, 600).TrimEnd() + "…";
        return t.Length == 0 ? null : t;
    }

    public static string TextForToday(AppDatabase db, IBusinessContext ctx)
    {
        try
        {
            var me = TenantContext.AppUserOf(db, ctx);
            if (me == null) return "";
            var stored = Stored(db, ctx, me, DateTime.Today);
            if (IsDue(stored)) Start(db, ctx, me);
            return stored?.FromAi == true ? stored.Text : "";
        }
        catch (Exception ex)
        {
            App.Log.Warning($"DaySummary: not shown ({ex.GetType().Name}: {ex.Message}).");
            return "";
        }
    }

    private static bool IsDue(AiDaySummary stored)
        => stored == null || RetryDue(stored.FromAi, stored.DateCreated, DateTime.Now);

    private static void Start(AppDatabase db, IBusinessContext ctx, AppUser me)
    {
        if (!InFlight.TryAdd(me.Id, true)) return;
        try
        {

            App.Commands.WriteDaySummary.InvokeAsync(
                new WriteDaySummaryModel { User = me, Language = UserLanguage(db, ctx) }, App.Security.TechnicalUsers.System);
        }
        catch
        {
            InFlight.TryRemove(me.Id, out _);
            throw;
        }
    }

    public static void WriteInBackground(AppUser person, string language)
    {
        if (person == null) return;
        InFlight[person.Id] = true;
        try
        {
            if (person.Account == null || !person.Account.IsActive) return;
            using var user = AmbientUser.Enter(person.Account);
            using var db = DbOf(person.Account);
            var ctx = new UserContext(person.Account);
            var me = TenantContext.AppUserOf(db, ctx);
            var tenant = TenantContext.Current(db, ctx);
            if (me == null || tenant == null) return;

            using var run = TenantRun.Enter(tenant);
            using var texts = Texts.For(tenant);
            var stored = Stored(db, ctx, me, DateTime.Today);
            if (IsDue(stored))
                Write(db, ctx, me, DateTime.Today, stored, WorkQueueUtils.Compute(db, ctx), language);
        }
        finally
        {
            InFlight.TryRemove(person.Id, out _);
        }
    }

    public static string RunMorning(AppDatabase db)
    {
        var now = DateTime.Now;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int written = 0, failed = 0, skipped = 0, left = 0;
        foreach (var tenant in TenantRun.Tenants(db).Where(t => t != null))
        {
            var people = db.TenantMembershipSet
                .Where(m => m.Tenant == tenant && m.Active && (m.ExpiresAt == null || m.ExpiresAt > now))
                .Select(m => m.User).ToList()
                .Where(u => u?.Account != null && u.Account.IsActive).Select(u => u.Account);
            foreach (var account in people)
            {
                if (clock.Elapsed > MorningBudget) { left++; continue; }
                try
                {
                    var fromAi = WriteMorning(account, tenant.Id, now);
                    if (fromAi == null) skipped++;
                    else if (fromAi.Value) written++;
                    else failed++;
                }
                catch (Exception ex)
                {
                    failed++;
                    App.Log.Error($"DaySummary: the morning summary of user {account.Id} failed.", ex);
                }
            }
        }
        return $"{written} summary(ies) of the day written, {failed} without AI, {skipped} skipped"
            + (left > 0 ? $", {left} left to the first view (budget)" : "");
    }

    private static bool? WriteMorning(BusinessUser account, Guid tenantId, DateTime now)
    {
        using var user = AmbientUser.Enter(account);
        using var db = DbOf(account);
        var ctx = new UserContext(account);
        var me = TenantContext.AppUserOf(db, ctx);
        var tenant = TenantContext.Current(db, ctx);
        if (me == null || tenant == null || tenant.Id != tenantId) return null;

        using var run = TenantRun.Enter(tenant);
        using var language = Texts.For(tenant);
        var stored = Stored(db, ctx, me, now.Date);
        if (!NeedsMorning(stored?.FromAi, stored?.DateCreated, now)) return null;
        var queue = WorkQueueUtils.Compute(db, ctx);
        if (queue.Items.Count == 0) return null;
        if (!InFlight.TryAdd(me.Id, true)) return null;
        try
        {
            return Write(db, ctx, me, now.Date, stored, queue, Texts.LanguageOf(tenant)?.ToString() ?? "en");
        }
        finally
        {
            InFlight.TryRemove(me.Id, out _);
        }
    }

    internal static bool NeedsMorning(bool? fromAi, DateTime? writtenAt, DateTime now)
        => fromAi != true || writtenAt == null || writtenAt.Value < now.Date + MorningAt;

    internal static bool RetryDue(bool fromAi, DateTime triedAt, DateTime now) => !fromAi && now - triedAt >= RetryAfter;

    private static AppDatabase DbOf(BusinessUser user)
        => ((IJetveoDatabaseProvider<AppDatabase>)App.Services.GetService(typeof(IJetveoDatabaseProvider<AppDatabase>)))
            .CreateDbContextForUser(user);

    private static AiDaySummary Stored(AppDatabase db, IBusinessContext ctx, AppUser me, DateTime today)
        => Scope.Owned(db.AiDaySummarySet, db, ctx).Where(s => s.User == me && s.Day == today)
            .OrderByDescending(s => s.DateCreated).FirstOrDefault();

    private static void Store(IBusinessContext ctx, AppUser me, Tenant tenant, DateTime today, AiDaySummary row, string text, bool fromAi)
    {
        using var w = DbOf(ctx.User);
        var rowId = row?.Id;
        var target = rowId == null ? null : w.AiDaySummarySet.FirstOrDefault(s => s.Id == rowId);
        if (target == null)
        {
            var meId = me.Id;
            var tenantId = tenant?.Id;

            target = w.AiDaySummarySet.Add(new AiDaySummary
            {
                User = w.AppUserSet.Single(u => u.Id == meId),
                Day = today,
                Tenant = tenantId == null ? null : w.TenantSet.Single(t => t.Id == tenantId),
                Text = text,
                FromAi = fromAi,
            });
        }
        target.Text = text;
        target.FromAi = fromAi;
        target.DateCreated = DateTime.Now;
        w.SaveChangesWithoutEventPropagation();
    }

    private static bool Write(AppDatabase db, IBusinessContext ctx, AppUser me, DateTime today, AiDaySummary row,
        WorkQueueUtils.QueueModel queue, string language)
    {
        var text = Generate(db, ctx, queue, language);

        if (text == null && row?.FromAi == true) return true;
        try
        {
            Store(ctx, me, TenantContext.Current(db, ctx), today, row, text ?? "", text != null);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"DaySummary: written but not stored ({ex.Message}).");
        }
        return text != null;
    }

    private static string Generate(AppDatabase db, IBusinessContext ctx, WorkQueueUtils.QueueModel queue, string language)
    {
        try
        {
            var input = Input(queue, language, DateTime.Now);
            if (GenerateOverride != null)
                return Tidy(GenerateOverride(Contract, input));
            if (!TenantConfig.AiGatewayOf(TenantContext.Current(db, ctx)?.Id).Enabled)
            {
                App.Log.Warning("DaySummary: not written, the AI gateway of the tenant is off or has no key.");
                return null;
            }
            var prompt = PromptLookup.Resolve(db, DefaultPromptFor.DAY_SUMMARY, null);
            if (prompt == null || string.IsNullOrWhiteSpace(prompt.Prompt))
            {
                App.Log.Warning("DaySummary: not written, no Prompt Setting with the default role DAY_SUMMARY is configured.");
                return null;
            }
            using (AiCostLedger.Label(prompt.Name))
                return Tidy(AiService.Run(db, AiService.ResolveSpec(prompt), prompt.Prompt.Trim() + "\n\n" + Contract, input));
        }
        catch (Exception ex)
        {
            App.Log.Warning($"DaySummary: the AI did not write it ({ex.GetType().Name}: {ex.Message}); no text is shown.");
            return null;
        }
    }

    private static string UserLanguage(AppDatabase db, IBusinessContext ctx)
    {
        var ui = CultureInfo.CurrentUICulture?.TwoLetterISOLanguageName;
        if (!string.IsNullOrEmpty(ui) && ui != "iv") return ui;
        return Texts.LanguageOf(TenantContext.Current(db, ctx))?.ToString() ?? "en";
    }
}
