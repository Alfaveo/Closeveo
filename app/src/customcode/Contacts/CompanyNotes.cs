namespace Closeveo;

using System;
using System.Linq;

public static class CompanyNotes
{
    public static IQueryable<Activity> Of(AppDatabase db, Company company)
    {
        var id = company?.Id ?? Guid.Empty;
        return db.ActivitySet.Where(a => a.Type == ActivityType.Note
            && a.ActivityState != ActivityState.CANCEL
            && (a.DefaultActivity == null || a.DefaultActivity.StepOperation == StepOperation.NONE)
            && ((a.Company != null && a.Company.Id == id)
                || (a.Deal != null && a.Deal.Company != null && a.Deal.Company.Id == id)
                || (a.Contact != null && a.Contact.Company != null && a.Contact.Company.Id == id)));
    }

    public static Activity Add(AppDatabase db, IBusinessContext ctx, Company company, string title, string text)
    {
        var me = UserUtils.CurrentAppUser(db, ctx.User);
        var name = string.IsNullOrWhiteSpace(title) ? App.Translations.Contacts.NoteDefaultTitle : title.Trim();
        var note = db.ActivitySet.Add(new Activity
        {
            Name = name,
            Description = text ?? "",
            Type = ActivityType.Note,
            ActivityState = ActivityState.CLOSE,
            AssignedTo = me,
            Company = company,
            PlannedTo = DateTime.Now,
            Source = ActivitySource.Manual,
            Tenant = company?.Tenant,
        });
        return note;
    }

    public static string Preview(string html)
    {
        var text = System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html ?? "", "<[^>]+>", " "));
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length > 200 ? text.Substring(0, 199) + "…" : text;
    }
}
