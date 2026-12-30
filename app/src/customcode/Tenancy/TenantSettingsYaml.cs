namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public class TenantDto
{
    public string Code { get; set; }
    public string Name { get; set; }
    public string IdentificationNumber { get; set; }
    public string VatIdentificationNumber { get; set; }
    public string Street { get; set; }
    public string City { get; set; }
    public string PostalCode { get; set; }
    public string Country { get; set; }
    public string BankAccount { get; set; }
    public string DefaultLanguage { get; set; }
    public string DefaultCurrency { get; set; }
    public bool? Active { get; set; }

    public bool? OrdersEnabled { get; set; }
    public bool? MachinesEnabled { get; set; }

    public bool? RetentionEnabled { get; set; }
    public List<TenantRoleDto> Roles { get; set; } = new List<TenantRoleDto>();
    public List<TenantIntegrationDto> Integrations { get; set; } = new List<TenantIntegrationDto>();
}

public class TenantRoleDto
{
    public string Code { get; set; }
    public string Name { get; set; }

    public List<string> Permissions { get; set; } = new List<string>();
}

public class TenantIntegrationDto
{

    public string Partner { get; set; }
    public string Url { get; set; }

    public string ApiKey { get; set; }
    public string RemoteTenantCode { get; set; }
    public bool? Enabled { get; set; }
    public string Note { get; set; }

    public Dictionary<string, string> Options { get; set; }
}

public class ErpTargetDto
{
    public string Code { get; set; }
    public string Name { get; set; }
    public string Adapter { get; set; }

    public string Tenant { get; set; }
    public string RemoteTenantCode { get; set; }
    public string Url { get; set; }

    public string ApiKey { get; set; }
    public string WebhookKey { get; set; }
    public string Transport { get; set; }
    public string FilePath { get; set; }
    public string DefaultUnitOfMeasure { get; set; }
    public decimal? DefaultVatRate { get; set; }
    public long? DefaultDueDays { get; set; }
    public bool? Enabled { get; set; }
    public bool? AutoExportOnWon { get; set; }
    public bool? SyncFromErp { get; set; }
}

public static class TenantSettingsYaml
{

    public static Dictionary<string, Tenant> ImportTenants(AppDatabase db, List<TenantDto> tenants, List<string> warnings)
    {
        var byCode = new Dictionary<string, Tenant>(StringComparer.OrdinalIgnoreCase);
        foreach (var dto in tenants ?? new List<TenantDto>())
        {
            if (string.IsNullOrWhiteSpace(dto?.Code)) { warnings.Add("A tenant without a code was skipped."); continue; }
            var t = TenantAdmin.UpsertTenant(db, dto.Code, dto.Name, out _);
            if (dto.IdentificationNumber != null) t.IdentificationNumber = dto.IdentificationNumber.Trim();
            if (dto.VatIdentificationNumber != null) t.VatIdentificationNumber = dto.VatIdentificationNumber.Trim();
            if (dto.Street != null) t.Street = dto.Street.Trim();
            if (dto.City != null) t.City = dto.City.Trim();
            if (dto.PostalCode != null) t.PostalCode = dto.PostalCode.Trim();
            if (dto.Country != null) t.Country = dto.Country.Trim().ToUpperInvariant();
            if (dto.BankAccount != null) t.BankAccount = dto.BankAccount.Trim();
            if (dto.DefaultLanguage != null) t.DefaultLanguage = dto.DefaultLanguage.Trim();
            if (dto.DefaultCurrency != null) t.DefaultCurrency = dto.DefaultCurrency.Trim().ToUpperInvariant();
            if (dto.Active.HasValue) t.Active = dto.Active.Value;
            if (dto.OrdersEnabled.HasValue) t.OrdersEnabled = dto.OrdersEnabled.Value;
            if (dto.MachinesEnabled.HasValue) t.MachinesEnabled = dto.MachinesEnabled.Value;
            if (dto.RetentionEnabled.HasValue) t.RetentionEnabled = dto.RetentionEnabled.Value;
            db.SaveChanges();
            byCode[t.Code] = t;

            foreach (var r in dto.Roles ?? new List<TenantRoleDto>())
            {
                if (string.IsNullOrWhiteSpace(r?.Code)) continue;
                var code = r.Code.Trim().ToUpperInvariant();
                var tenantId = t.Id;
                var role = db.RoleSet.FirstOrDefault(x => x.Code == code && x.Tenant.Id == tenantId);
                if (role == null)
                {

                    var roleId = db.RoleSet.Add(new Role { Code = code, Name = string.IsNullOrWhiteSpace(r.Name) ? code : r.Name.Trim(), Tenant = t }).Id;
                    db.SaveChanges();
                    role = db.RoleSet.First(x => x.Id == roleId);
                }
                if (!string.IsNullOrWhiteSpace(r.Name)) role.Name = r.Name.Trim();
                if (role.Permissions == null) { warnings.Add($"Tenant {t.Code}, role {code}: the permission list could not be read, permissions not set."); db.SaveChanges(); continue; }
                foreach (var p in r.Permissions ?? new List<string>())
                {
                    var permissionCode = (p ?? "").Trim();
                    var permission = Permission.AllEntries.ToList().FirstOrDefault(x => string.Equals(x.Code, permissionCode, StringComparison.OrdinalIgnoreCase));
                    if (permission == null) { warnings.Add($"Tenant {t.Code}, role {code}: unknown permission '{p}' skipped."); continue; }
                    if (!role.Permissions.Any(x => x.Id == permission.Id)) role.Permissions.Add(permission);
                }
                db.SaveChanges();
            }

            foreach (var i in dto.Integrations ?? new List<TenantIntegrationDto>())
            {
                var partnerCode = (i?.Partner ?? "").Trim().ToUpperInvariant();
                var partner = Module.AllEntries.ToList().FirstOrDefault(x => x.Code == partnerCode);
                if (partner == null) { warnings.Add($"Tenant {t.Code}: unknown integration partner '{i?.Partner}' skipped."); continue; }
                var tenantId = t.Id;
                var row = db.TenantModuleSet.Where(x => x.Tenant.Id == tenantId).ToList().FirstOrDefault(x => x.Partner != null && x.Partner.Id == partner.Id)
                    ?? db.TenantModuleSet.Add(new TenantModule { Tenant = t, Partner = partner, Url = "", ApiKey = "", RemoteTenantCode = "", Note = "", Enabled = true });

                if (i.Url != null && (partnerCode == TenantConfig.AiGateway || partnerCode == TenantConfig.Odorik || partnerCode == TenantConfig.Registries))
                    warnings.Add($"Tenant {t.Code}: module {partnerCode}: the address from the file is skipped, set it in Settings › Modules.");
                else if (i.Url != null) row.Url = i.Url.Trim();
                if (i.ApiKey != null) row.ApiKey = i.ApiKey.Trim();
                if (i.RemoteTenantCode != null) row.RemoteTenantCode = i.RemoteTenantCode.Trim();
                if (i.Enabled.HasValue) row.Enabled = i.Enabled.Value;
                if (i.Note != null) row.Note = i.Note;

                if (i.Options != null) TenantConfig.SetOptions(row, ModuleCatalog.KnownOptions(partnerCode, i.Options, w => warnings.Add($"Tenant {t.Code}: {w}")));
                db.SaveChanges();
            }
        }
        return byCode;
    }

    public static Dictionary<string, ErpTarget> ImportErpTargets(AppDatabase db, List<ErpTargetDto> targets, List<string> warnings)
    {
        var byCode = new Dictionary<string, ErpTarget>(StringComparer.OrdinalIgnoreCase);
        foreach (var dto in targets ?? new List<ErpTargetDto>())
        {
            if (string.IsNullOrWhiteSpace(dto?.Code)) { warnings.Add("An ERP target without a code was skipped."); continue; }
            var code = dto.Code.Trim();
            var row = db.ErpTargetSet.ToList().FirstOrDefault(t => string.Equals((t.Code ?? "").Trim(), code, StringComparison.OrdinalIgnoreCase));
            var tenantCode = (dto.Tenant ?? "").Trim().ToUpperInvariant();
            var tenant = tenantCode.Length == 0 ? null : db.TenantSet.FirstOrDefault(t => t.Code == tenantCode);
            if (tenantCode.Length > 0 && tenant == null)
                warnings.Add($"ERP target {code}: unknown tenant '{dto.Tenant}' - add it to tenants: first; {(row == null ? "skipped" : "left unchanged")}.");
            if (row == null)
            {

                var owner = tenant ?? (tenantCode.Length == 0 ? TenantRun.Ambient(db) : null);
                if (owner == null)
                {
                    if (tenantCode.Length == 0) warnings.Add($"ERP target {code}: a new target needs a tenant - skipped.");
                    continue;
                }
                row = db.ErpTargetSet.Add(new ErpTarget
                {
                    Tenant = owner,
                    Code = code,
                    Name = "",
                    Adapter = "",
                    RemoteTenantCode = "",
                    Url = "",
                    ApiKey = "",
                    Transport = "",
                    FilePath = "",
                    WebhookKey = "",
                    DefaultUnitOfMeasure = "",
                });
            }
            if (dto.Name != null) row.Name = dto.Name.Trim();
            if (dto.Adapter != null) row.Adapter = dto.Adapter.Trim().ToUpperInvariant();
            if (tenant != null) row.Tenant = tenant;
            if (dto.RemoteTenantCode != null) row.RemoteTenantCode = dto.RemoteTenantCode.Trim();
            if (dto.Url != null) row.Url = dto.Url.Trim();
            if (dto.ApiKey != null) row.ApiKey = dto.ApiKey.Trim();
            if (dto.WebhookKey != null) row.WebhookKey = dto.WebhookKey.Trim();
            if (dto.Transport != null) row.Transport = dto.Transport.Trim().ToUpperInvariant();
            if (dto.FilePath != null) row.FilePath = dto.FilePath.Trim();
            if (dto.DefaultUnitOfMeasure != null) row.DefaultUnitOfMeasure = dto.DefaultUnitOfMeasure.Trim();
            if (dto.DefaultVatRate.HasValue) row.DefaultVatRate = dto.DefaultVatRate.Value;
            if (dto.DefaultDueDays.HasValue) row.DefaultDueDays = dto.DefaultDueDays.Value;
            if (dto.Enabled.HasValue) row.Enabled = dto.Enabled.Value;
            if (dto.AutoExportOnWon.HasValue) row.AutoExportOnWon = dto.AutoExportOnWon.Value;
            if (dto.SyncFromErp.HasValue) row.SyncFromErp = dto.SyncFromErp.Value;
            var error = ErpTargets.ValidationError(row);
            if (error != null) warnings.Add($"ERP target {code}: {error}");
            db.SaveChanges();
            byCode[code] = row;
        }
        return byCode;
    }

    public static List<TenantDto> ExportTenants(AppDatabase db) =>
        db.TenantSet.OrderBy(t => t.Code).ToList().Select(t => new TenantDto
        {
            Code = t.Code,
            Name = t.Name,
            IdentificationNumber = t.IdentificationNumber,
            VatIdentificationNumber = t.VatIdentificationNumber,
            Street = t.Street,
            City = t.City,
            PostalCode = t.PostalCode,
            Country = t.Country,
            BankAccount = t.BankAccount,
            DefaultLanguage = t.DefaultLanguage,
            DefaultCurrency = t.DefaultCurrency,
            Active = t.Active,
            OrdersEnabled = t.OrdersEnabled,
            MachinesEnabled = t.MachinesEnabled,
            RetentionEnabled = t.RetentionEnabled,
            Roles = db.RoleSet.Where(r => r.Tenant.Id == t.Id).OrderBy(r => r.Code).ToList()
                .Select(r => new TenantRoleDto { Code = r.Code, Name = r.Name, Permissions = r.Permissions.Select(p => p.Code).OrderBy(c => c).ToList() }).ToList(),
            Integrations = db.TenantModuleSet.Where(i => i.Tenant.Id == t.Id).ToList()
                .Select(i => new TenantIntegrationDto { Partner = i.Partner?.Code, Url = i.Url, RemoteTenantCode = i.RemoteTenantCode, Enabled = i.Enabled, Note = i.Note,
                    Options = TenantConfig.ParseOptions(i.Options ?? "") is var o && o.Count > 0 ? o : null }).ToList(),
        }).ToList();

    public static List<ErpTargetDto> ExportErpTargets(AppDatabase db) =>
        db.ErpTargetSet.ToList().OrderBy(t => t.Code).Select(t => new ErpTargetDto
        {
            Code = t.Code,
            Name = t.Name,
            Adapter = t.Adapter,
            Tenant = t.Tenant?.Code ?? "",
            RemoteTenantCode = t.RemoteTenantCode,
            Url = t.Url,
            Transport = t.Transport,
            FilePath = t.FilePath,
            DefaultUnitOfMeasure = t.DefaultUnitOfMeasure,
            DefaultVatRate = t.DefaultVatRate,
            DefaultDueDays = t.DefaultDueDays,
            Enabled = t.Enabled,
            AutoExportOnWon = t.AutoExportOnWon,
            SyncFromErp = t.SyncFromErp,
        }).ToList();
}
