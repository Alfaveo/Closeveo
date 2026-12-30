namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public sealed class ErpTargetSpec
{
    public string Code = "";
    public string Name = "";
    public string Adapter = "";
    public string TenantCode = "";

    public Tenant TenantEntity;
    public string RemoteTenantCode = "";
    public string Url = "";
    public string ApiKey = "";
    public string Transport = ErpTargets.TransportApi;
    public string FilePath = "";
    public string WebhookKey = "";
    public string DefaultUnitOfMeasure = "";
    public decimal DefaultVatRate;
    public int DefaultDueDays;
    public bool Enabled = true;
    public bool AutoExportOnWon;
    public bool SyncFromErp;

    public ErpTarget Entity;

    public bool IsDefault => Entity == null;

    public string System => Code;
    public ErpCapabilities Capabilities => ErpAdapters.CapabilitiesOf(Adapter);
    public bool Can(ErpCapabilities capability) => (Capabilities & capability) == capability;
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(ApiKey);

    public string Label => string.IsNullOrWhiteSpace(Adapter) ? Code : string.IsNullOrWhiteSpace(Name) || Name == Code ? $"{Code} ({Adapter})" : $"{Name} ({Code}, {Adapter})";

    public override string ToString() => Label;
}

public static class ErpTargets
{

    public const string DefaultCode = "FlowERP";

    public const string DefaultAlias = "DEFAULT";

    public const string Auto = "auto";

    public const string AdapterFlowErp = "FLOWERP";
    public const string AdapterMoneyS4 = "MONEYS4";
    public const string AdapterFaktApp = "FAKTAPP";
    public const string AdapterMakej = "MAKEJ";
    public static readonly string[] Adapters = { AdapterFlowErp, AdapterMoneyS4, AdapterFaktApp, AdapterMakej };

    public const string TransportApi = "API";
    public const string TransportFile = "FILE";
    public const string TransportSql = "SQL";
    public static readonly string[] Transports = { TransportApi, TransportFile, TransportSql };

    public static bool IsKnownAdapter(string adapter) => Array.IndexOf(Adapters, (adapter ?? "").Trim().ToUpperInvariant()) >= 0;
    public static bool IsKnownTransport(string transport) => string.IsNullOrWhiteSpace(transport) || Array.IndexOf(Transports, transport.Trim().ToUpperInvariant()) >= 0;

    public static ErpTargetSpec Of(ErpTarget target)
    {
        if (target == null)
            return null;
        return new ErpTargetSpec
        {
            Code = (target.Code ?? "").Trim(),
            Name = (target.Name ?? "").Trim(),
            Adapter = (target.Adapter ?? "").Trim().ToUpperInvariant(),
            TenantCode = target.Tenant?.Code ?? "",
            TenantEntity = target.Tenant,
            RemoteTenantCode = (target.RemoteTenantCode ?? "").Trim(),
            Url = (target.Url ?? "").Trim(),
            ApiKey = (target.ApiKey ?? "").Trim(),
            Transport = string.IsNullOrWhiteSpace(target.Transport) ? TransportApi : target.Transport.Trim().ToUpperInvariant(),
            FilePath = (target.FilePath ?? "").Trim(),
            WebhookKey = (target.WebhookKey ?? "").Trim(),
            DefaultUnitOfMeasure = (target.DefaultUnitOfMeasure ?? "").Trim(),
            DefaultVatRate = target.DefaultVatRate,
            DefaultDueDays = (int)target.DefaultDueDays,
            Enabled = target.Enabled,
            AutoExportOnWon = target.AutoExportOnWon,
            SyncFromErp = target.SyncFromErp,
            Entity = target,
        };
    }

    public static List<ErpTargetSpec> All(AppDatabase db)
    {
        var rows = db.ErpTargetSet.ToList().Select(Of).Where(t => t.Code.Length > 0).OrderByDescending(t => t.Enabled).ThenBy(t => t.Code, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var tenant in db.TenantSet.Where(t => t.Active).OrderBy(t => t.Code).ToList())
            foreach (var implicitTarget in new[] { Implicit(db, tenant), ImplicitMakej(db, tenant) })
                if (implicitTarget != null && !rows.Any(r => string.Equals(r.Code, implicitTarget.Code, StringComparison.OrdinalIgnoreCase)))
                    rows.Add(implicitTarget);
        return rows;
    }

    private static string ImplicitCode(AppDatabase db, Tenant tenant, string bare)
    {
        var owner = db.ErpLinkSet.Where(l => l.ErpSystem == bare).Select(l => new { l.Tenant.Id, l.Tenant.Code }).ToList()
            .GroupBy(l => l).OrderByDescending(g => g.Count()).ThenBy(g => g.Key.Code, StringComparer.Ordinal).FirstOrDefault()?.Key;
        return owner?.Id == tenant.Id ? bare : bare + "-" + tenant.Code;
    }

    public static List<ErpTargetSpec> Enabled(AppDatabase db) => All(db).Where(t => t.Enabled).ToList();

    public static ErpTargetSpec ByCode(AppDatabase db, string code)
    {
        var c = (code ?? "").Trim();
        if (c.Length == 0 || string.Equals(c, Auto, StringComparison.OrdinalIgnoreCase))
            return null;
        if (string.Equals(c, DefaultAlias, StringComparison.OrdinalIgnoreCase))
            c = DefaultCode;
        return All(db).FirstOrDefault(t => string.Equals(t.Code, c, StringComparison.OrdinalIgnoreCase));
    }

    public static ErpTargetSpec ForProduct(AppDatabase db, Product product, Tenant dealTenant = null)
    {
        var seen = 0;
        for (var p = product; p != null && seen < 8; p = p.ParentProduct, seen++)
        {
            var target = p.ErpTarget;
            if (target != null)
                return Of(target);
        }
        return ForTenant(db, product?.Tenant ?? dealTenant);
    }

    public static ErpTargetSpec ForDeal(AppDatabase db, Deal deal) => deal == null ? null : ForProduct(db, deal.Product, deal.Tenant);

    public static ErpTargetSpec ForTenant(AppDatabase db, Tenant tenant)
    {
        if (tenant == null)
            return null;
        var tenantId = tenant.Id;

        var rows = db.ErpTargetSet.Where(t => t.Tenant.Id == tenantId).ToList().Where(t => t.Enabled && !IsDeliveryApp(t.Adapter)).ToList();
        if (rows.Count == 1)
            return Of(rows[0]);

        var ordering = rows.Select(Of).Where(t => t.Can(ErpCapabilities.Orders)).ToList();
        if (ordering.Count == 1)
            return ordering[0];
        return rows.Count == 0 ? Implicit(db, tenant) : null;
    }

    public static ErpTargetSpec Implicit(AppDatabase db, Tenant tenant)
    {
        if (db == null || tenant == null)
            return null;
        var tenantId = tenant.Id;
        var row = db.TenantModuleSet.Where(i => i.Tenant.Id == tenantId && i.Enabled).ToList()
            .FirstOrDefault(i => i.Partner != null && i.Partner.Id == Module.FLOWERP.Id && !string.IsNullOrWhiteSpace(i.Url));
        if (row == null)
            return null;
        return new ErpTargetSpec
        {
            Code = ImplicitCode(db, tenant, DefaultCode),
            Name = $"FlowERP of {tenant.Name} (tenant integration)",
            Adapter = AdapterFlowErp,
            Url = row.Url.Trim(),
            ApiKey = (row.ApiKey ?? "").Trim(),
            RemoteTenantCode = (row.RemoteTenantCode ?? "").Trim(),
            DefaultUnitOfMeasure = "Piece",
            Enabled = true,
            TenantCode = tenant.Code,
            TenantEntity = tenant,
        };
    }

    public static bool IsDeliveryApp(string adapter) => string.Equals((adapter ?? "").Trim(), AdapterMakej, StringComparison.OrdinalIgnoreCase);

    public static ErpTargetSpec MakejFor(AppDatabase db, Deal deal)
    {
        var tenant = deal?.Tenant;
        if (tenant == null)
            return null;
        var tenantId = tenant.Id;
        var own = db.ErpTargetSet.Where(t => t.Tenant.Id == tenantId).ToList().Where(t => t.Enabled && IsDeliveryApp(t.Adapter))
            .OrderBy(t => string.Equals(t.Code?.Trim(), AdapterMakej, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(t => t.Code).ToList();
        return own.Count > 0 ? Of(own[0]) : ImplicitMakej(db, tenant);
    }

    public static ErpTargetSpec ImplicitMakej(AppDatabase db, Tenant tenant)
    {
        if (db == null || tenant == null)
            return null;
        var tenantId = tenant.Id;
        var row = db.TenantModuleSet.Where(i => i.Tenant.Id == tenantId && i.Enabled).ToList()
            .FirstOrDefault(i => i.Partner != null && i.Partner.Id == Module.MAKEJ.Id && !string.IsNullOrWhiteSpace(i.Url));
        if (row == null)
            return null;
        return new ErpTargetSpec
        {
            Code = ImplicitCode(db, tenant, AdapterMakej),
            Name = $"Makej of {tenant.Name} (tenant integration)",
            Adapter = AdapterMakej,
            Url = row.Url.Trim(),
            ApiKey = (row.ApiKey ?? "").Trim(),
            RemoteTenantCode = (row.RemoteTenantCode ?? "").Trim(),
            Enabled = true,
            TenantCode = tenant.Code,
            TenantEntity = tenant,
        };
    }

    public static ErpTargetSpec Resolve(AppDatabase db, string code, Deal deal)
    {
        var c = (code ?? "").Trim();
        if (c.Length == 0 || string.Equals(c, Auto, StringComparison.OrdinalIgnoreCase))
            return ForDeal(db, deal);
        if (string.Equals(c, AdapterMakej, StringComparison.OrdinalIgnoreCase))
            return MakejFor(db, deal) ?? ByCode(db, c);
        if (string.Equals(c, DefaultAlias, StringComparison.OrdinalIgnoreCase) || string.Equals(c, DefaultCode, StringComparison.OrdinalIgnoreCase))
        {
            var bare = ByCode(db, c);
            return bare != null && bare.TenantEntity?.Id == deal?.Tenant?.Id ? bare : Implicit(db, deal?.Tenant) ?? bare;
        }
        return ByCode(db, c);
    }

    public static string TenantMismatch(AppDatabase db, ErpTargetSpec target, Deal deal, Company company)
    {
        if (target == null)
            return null;
        var targetTenant = target.TenantEntity;
        var recordTenant = deal?.Tenant ?? company?.Tenant;
        if (targetTenant != null && recordTenant != null && targetTenant.Id == recordTenant.Id)
            return null;
        var what = deal != null ? $"Deal '{ErpMapper.DealLabel(deal)}'" : $"Company '{company.Name}'";
        return $"{what} belongs to tenant {recordTenant?.Code ?? "-"}, but the ERP target {target.Label} belongs to {targetTenant?.Code ?? "-"} - nothing was sent. "
            + "Give the product a target of the deal's tenant (or move the deal).";
    }

    public static List<ErpTargetSpec> ForCompany(AppDatabase db, Company company)
    {
        if (company == null)
            return new List<ErpTargetSpec>();
        var systems = db.ErpLinkSet.Where(l => l.Company == company && l.Kind == ErpLedger.KindCompany).Select(l => l.ErpSystem).ToList()
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return systems.Select(s => ByCode(db, s)).Where(t => t != null).ToList();
    }

    public static List<ErpTargetSpec> ForDealTab(AppDatabase db, Deal deal)
    {
        var result = new List<ErpTargetSpec>();
        var own = ForDeal(db, deal);
        if (own != null)
            result.Add(own);
        if (deal == null)
            return result;
        foreach (var system in db.ErpLinkSet.Where(l => l.Deal == deal).Select(l => l.ErpSystem).ToList().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (result.Any(t => string.Equals(t.Code, system, StringComparison.OrdinalIgnoreCase)))
                continue;
            var target = ByCode(db, system) ?? new ErpTargetSpec { Code = system, Name = system, Adapter = "", Enabled = false };
            result.Add(target);
        }
        return result;
    }

    public static string DeliveryAppOf(Product product)
    {
        var seen = 0;
        for (var p = product; p != null && seen < 8; p = p.ParentProduct, seen++)
        {
            var value = ErpDelivery.AppOf(SafeDeliveredIn(p));
            if (value.Length > 0)
                return value;
        }
        return ErpDelivery.AppNone;
    }

    public static string EffectiveDeliveryApp(Product product, PriceTier tier)
    {
        var own = tier == null ? "" : ErpDelivery.AppOf(SafeDeliveredIn(tier));
        return own.Length > 0 ? own : DeliveryAppOf(product);
    }

    private static DeliveryApp SafeDeliveredIn(Product p) { try { return p.DeliveredIn; } catch (Exception) { return null; } }
    private static DeliveryApp SafeDeliveredIn(PriceTier t) { try { return t.DeliveredIn; } catch (Exception) { return null; } }

    public static string EffectiveDeliveryApp(Deal deal) => deal == null ? ErpDelivery.AppNone : EffectiveDeliveryApp(deal.Product, deal.PriceTier);

    public static string ValidationError(ErpTarget target)
    {
        if (target == null)
            return "There is no target.";
        if (string.IsNullOrWhiteSpace(target.Code))
            return "Code is required (the ledger and erp:// URLs name the target by it).";
        if (target.Code.Trim().Any(char.IsWhiteSpace) || target.Code.Trim().Contains('/'))
            return "Code must be one word without a slash (it is used in erp://<CODE>/<operation>).";
        if (string.Equals(target.Code.Trim(), Auto, StringComparison.OrdinalIgnoreCase) || string.Equals(target.Code.Trim(), DefaultAlias, StringComparison.OrdinalIgnoreCase))
            return $"'{target.Code}' is reserved.";
        if (!IsKnownAdapter(target.Adapter))
            return $"Adapter must be one of {string.Join(", ", Adapters)}.";
        if (!IsKnownTransport(target.Transport))
            return $"Transport must be one of {string.Join(", ", Transports)} (or empty = API).";
        var transport = string.IsNullOrWhiteSpace(target.Transport) ? TransportApi : target.Transport.Trim();
        if (target.Enabled && string.Equals(transport, TransportApi, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(target.Url) || string.IsNullOrWhiteSpace(target.ApiKey)))
            return "An enabled API target needs Url and API key.";
        if (!string.IsNullOrWhiteSpace(target.Url) && !Uri.TryCreate(target.Url.Trim(), UriKind.Absolute, out _))
            return $"Url '{target.Url}' is not an absolute URL.";
        return null;
    }

    public static bool CodeIsSound(string code)
    {
        var c = (code ?? "").Trim();
        return c.Length > 0 && !c.Any(char.IsWhiteSpace) && !c.Contains('/')
            && !string.Equals(c, Auto, StringComparison.OrdinalIgnoreCase) && !string.Equals(c, DefaultAlias, StringComparison.OrdinalIgnoreCase);
    }

    public static string NextCode(AppDatabase db, IBusinessContext ctx, Tenant tenant, string adapter)
    {
        var a = (adapter ?? "").Trim().ToUpperInvariant();
        if (a.Length == 0 || db == null) return a;
        if (tenant != null && !string.IsNullOrWhiteSpace(tenant.Code)) a += "-" + tenant.Code.Trim().ToUpperInvariant();
        var taken = new HashSet<string>(Scope.ErpTargets(db.ErpTargetSet, db, ctx).Select(x => x.Code).ToList().Select(c => (c ?? "").Trim().ToUpperInvariant()));
        if (!taken.Contains(a)) return a;
        for (var i = 2; ; i++) if (!taken.Contains(a + i)) return a + i;
    }

    public static bool UrlIsSound(string url) => string.IsNullOrWhiteSpace(url) || Uri.TryCreate(url.Trim(), UriKind.Absolute, out _);

    public static bool IsFlowErp(ErpTarget target) => string.Equals((target?.Adapter ?? "").Trim(), AdapterFlowErp, StringComparison.OrdinalIgnoreCase);
    public static bool IsFaktApp(ErpTarget target) => string.Equals((target?.Adapter ?? "").Trim(), AdapterFaktApp, StringComparison.OrdinalIgnoreCase);

    public static string NewWebhookKey(AppDatabase db, IBusinessContext ctx, ErpTarget target)
    {
        if (target == null || !IsFaktApp(target)) throw new BusinessException(App.Translations.Modules.WebhookKeyOnlyFaktApp);
        Access.RequireOn(ctx, db, Permission.IntegrationsManage, target.Tenant);
        target.WebhookKey = InboundAuth.NewKey();
        db.SaveChanges();
        App.Log.Info($"ErpTargets: new webhook key of '{target.Code}' by {ctx?.User?.Name}.");
        return Texts.Format(App.Translations.Modules.FaktAppWebhookSet, OAuthState.InstanceBaseUrl() + "/api/v1/faktapp/invoice", target.WebhookKey);
    }

    public static string Describe(ErpTargetSpec target) =>
        target == null ? "" : $"{target.Label}: {ErpAdapters.DescribeCapabilities(target.Capabilities)}";
}
