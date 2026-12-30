namespace Closeveo;

using System.Linq;

public sealed class CrmSearch
{
    private readonly AppDatabase db;
    private readonly IBusinessContext ctx;
    private readonly string key;

    public CrmSearch(string term, AppDatabase db, IBusinessContext ctx)
    {
        this.db = db;
        this.ctx = ctx;
        key = (term ?? "").Trim().ToLowerInvariant();
    }

    public static bool Ready(string term) => (term ?? "").Trim().Length >= 2;

    public IQueryable<Company> Companies()
        => !Ready(key) ? db.CompanySet.Where(c => false) : Scope.Companies(db, ctx).Where(c =>
            c.Name.ToLower().Contains(key) || c.ICO.Contains(key) || c.VAT.ToLower().Contains(key)
            || c.City.ToLower().Contains(key) || c.Web.ToLower().Contains(key));

    public IQueryable<Contact> Contacts()
    {
        if (!Ready(key)) return db.ContactSet.Where(c => false);
        var digits = key.All(c => char.IsDigit(c) || " +()-.".Contains(c))
            ? new string(key.Where(char.IsDigit).ToArray()) : "";
        return Scope.Contacts(db, ctx).Where(c =>
            (c.Name + " " + c.Surname).ToLower().Contains(key)
            || (c.Surname + " " + c.Name).ToLower().Contains(key)
            || c.Email.ToLower().Contains(key) || c.Phone.Contains(key)
            || (digits.Length >= 2 && c.PhoneSearch.Contains(digits))
            || c.Company.Name.ToLower().Contains(key));
    }

    public IQueryable<Deal> Deals(bool inquiries)
        => !Ready(key) ? db.DealSet.Where(d => false) : Scope.Deals(db, ctx)
            .Where(d => (d.DealStage == DealStage._0NONE) == inquiries)
            .Where(d => d.Name.ToLower().Contains(key) || d.DealNumber.ToLower().Contains(key)
                || d.Company.Name.ToLower().Contains(key)
                || (d.Contact.Name + " " + d.Contact.Surname).ToLower().Contains(key));

    public IQueryable<Activity> Activities()
        => !Ready(key) ? db.ActivitySet.Where(a => false) : Scope.Activities(db, ctx).Where(a =>
            a.Name.ToLower().Contains(key) || a.OneLine.ToLower().Contains(key)
            || a.EmailSubject.ToLower().Contains(key) || a.Company.Name.ToLower().Contains(key)
            || (a.Contact.Name + " " + a.Contact.Surname).ToLower().Contains(key));

    public IQueryable<GeneratedDocument> Documents()
        => !Ready(key) ? db.GeneratedDocumentSet.Where(d => false)
            : Scope.Documents(db.GeneratedDocumentSet, db, ctx).Where(d =>
                d.Name.ToLower().Contains(key) || d.DocumentNumber.ToLower().Contains(key)
                || (d.Contact.Name + " " + d.Contact.Surname).ToLower().Contains(key)
                || d.Contact.Company.Name.ToLower().Contains(key));

    public IQueryable<SalesOrder> Orders()
        => !Ready(key) ? db.SalesOrderSet.Where(o => false)
            : Scope.SalesOrders(db.SalesOrderSet, db, ctx).Where(o =>
                o.Number.ToLower().Contains(key) || o.ExternalId.ToLower().Contains(key)
                || o.EndCustomer.Name.ToLower().Contains(key) || o.Deal.Company.Name.ToLower().Contains(key));

    public IQueryable<Machine> Machines()
        => !Ready(key) ? db.MachineSet.Where(m => false) : Scope.Machines(db.MachineSet, db, ctx).Where(m =>
            m.ModelName.ToLower().Contains(key) || m.SerialNumber.ToLower().Contains(key)
            || m.InstallationPlace.ToLower().Contains(key) || m.EndCustomer.Name.ToLower().Contains(key)
            || m.Partner.Name.ToLower().Contains(key));

    public bool NoMatches() => Ready(key) && !Companies().Any() && !Contacts().Any()
        && !Deals(false).Any() && !Deals(true).Any() && !Activities().Any() && !Documents().Any()
        && !Orders().Any() && !Machines().Any();
}
