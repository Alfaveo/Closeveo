namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class Establishments
{

    public const string LedgerKind = "ESTABLISHMENT";

    public static IQueryable<Establishment> Visible(IQueryable<Establishment> set, AppDatabase db, IBusinessContext ctx)
    {
        var companies = Scope.Companies(db.CompanySet, db, ctx).Select(c => c.Id);
        return set.Where(e => e.Company == null || companies.Contains(e.Company.Id));
    }

    public static List<Establishment> OfCompany(AppDatabase db, Company company) =>
        company == null ? new List<Establishment>() : db.EstablishmentSet.Where(e => e.Company == company).ToList().OrderBy(e => e.Name).ToList();

    public static List<ErpEstablishmentData> ForErp(AppDatabase db, Company company) =>
        OfCompany(db, company).Select(ErpMapper.Establishment).ToList();

    public static string ExternalIdOfContact(Contact contact)
    {
        if (contact == null)
            return null;
        try
        {
            var e = contact.Establishment;
            return e == null ? null : ErpExternalId.Of(LedgerKind, e.Id.ToString());
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static IQueryable<Establishment> OptionsFor(IQueryable<Establishment> set, Contact contact)
        => OptionsFor(set, contact?.Company, contact?.Establishment);

    public static IQueryable<Establishment> OptionsFor(IQueryable<Establishment> set, Company company, Establishment own)
    {
        if (company == null)
            return own == null ? set.Where(e => false) : set.Where(e => e == own);
        return own == null ? set.Where(e => e.Company == company && !e.Closed) : set.Where(e => e == own || (e.Company == company && !e.Closed));
    }

    public static string Describe(Establishment e)
    {
        if (e == null)
            return "";
        var address = string.Join(", ", new[] { e.Street, e.City }.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()));
        return (e.Name ?? "").Trim() + (string.IsNullOrWhiteSpace(e.Type) ? "" : $" ({e.Type.Trim()})") + (address.Length > 0 ? ", " + address : "") + (e.Closed ? " - closed" : "");
    }
}
