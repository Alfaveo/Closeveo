namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

public static class TenantRun
{
    private static readonly AsyncLocal<Guid?> ambient = new AsyncLocal<Guid?>();
    private static readonly Dictionary<string, int> cursor = new Dictionary<string, int>();
    private static readonly object gate = new object();

    public static Guid? AmbientId => ambient.Value;

    public static Tenant Ambient(AppDatabase db)
    {
        var id = ambient.Value;
        return id == null || db == null ? null : db.TenantSet.FirstOrDefault(t => t.Id == id);
    }

    public static IDisposable Enter(Tenant tenant) => Enter(tenant?.Id);

    public static IDisposable Enter(Guid? tenantId)
    {
        var previous = ambient.Value;
        ambient.Value = tenantId;
        return new Restore(previous);
    }

    public static IDisposable ForUser(AppUser user)
    {
        if (ambient.Value != null || user == null) return new Restore(ambient.Value);
        return Enter(user.HomeTenant?.Id ?? user.CurrentTenant?.Id);
    }

    public static IDisposable ForUser(AppDatabase db, AppUser user)
    {
        if (db != null) TenantConfig.Warm(db);
        if (ambient.Value != null || user == null) return new Restore(ambient.Value);
        var tenantId = user.HomeTenant?.Id ?? user.CurrentTenant?.Id;
        if (tenantId == null && db != null)
        {
            var uid = user.Id;
            tenantId = db.TenantMembershipSet
                .Where(m => m.User.Id == uid && m.Active && m.Tenant != null && m.Tenant.Active)
                .OrderBy(m => m.Tenant.Code)
                .Select(m => (Guid?)m.Tenant.Id)
                .FirstOrDefault();
        }
        return Enter(tenantId);
    }

    public static T In<T>(Tenant tenant, Func<T> body)
    {
        using (Enter(tenant)) return body();
    }

    public static void In(Tenant tenant, Action body)
    {
        using (Enter(tenant)) body();
    }

    public static List<Tenant> Tenants(AppDatabase db)
    {
        var active = db.TenantSet.Where(t => t.Active).ToList();
        if (active.Count == 0)
            return active;
        var suspended = db.TenantSubscriptionSet.Where(s => s.SuspendedAt != null).Select(s => s.Tenant.Id).ToList();
        return active.Where(t => !suspended.Contains(t.Id)).OrderBy(t => t.Code).ToList();
    }

    public static int Each(AppDatabase db, string job, Action<Tenant> body, TimeSpan? budget = null)
    {
        var tenants = Tenants(db);
        if (tenants.Count == 0) return 0;
        TenantConfig.Warm(db);
        int start;
        lock (gate)
        {
            cursor.TryGetValue(job, out start);
            cursor[job] = (start + 1) % Math.Max(1, tenants.Count);
        }
        var clock = Stopwatch.StartNew();
        var ran = 0;
        for (var i = 0; i < tenants.Count; i++)
        {
            if (budget.HasValue && clock.Elapsed > budget.Value)
            {
                App.Log.Info($"TenantRun {job}: time budget used after {ran} of {tenants.Count} tenant(s); the rest run next time.");
                break;
            }
            var tenant = tenants[(start + i) % tenants.Count];
            using (Enter(tenant))
            {
                try
                {
                    body(tenant);
                    ran++;
                }
                catch (Exception ex)
                {
                    App.Log.Error($"TenantRun {job}: tenant {tenant?.Code ?? "(none)"} failed: {ex.Message}", ex);
                }
            }
        }
        return ran;
    }

    private sealed class Restore : IDisposable
    {
        private readonly Guid? previous;
        private bool done;
        public Restore(Guid? previous) { this.previous = previous; }
        public void Dispose()
        {
            if (done) return;
            done = true;
            ambient.Value = previous;
        }
    }
}
