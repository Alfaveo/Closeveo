namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public static class ActivityUtils
{

    public static IQueryable<Activity> OfCustomer(IQueryable<Activity> set, Deal deal, Contact contact)
    {
        var company = deal?.Company ?? contact?.Company;
        var person = contact ?? deal?.Contact;
        var dealId = deal != null ? deal.Id : Guid.Empty;
        var companyId = company != null ? company.Id : Guid.Empty;
        var contactId = person != null ? person.Id : Guid.Empty;
        return set.Where(x =>
            (x.Deal != null && (x.Deal.Id == dealId || (x.Deal.Company != null && x.Deal.Company.Id == companyId)))
            || (x.Contact != null && x.Contact.Id == contactId));
    }

    public static IQueryable<Activity> OfCustomer(AppDatabase db, Deal deal, Contact contact)
    {
        var company = deal?.Company ?? contact?.Company;
        var person = contact ?? deal?.Contact;
        var contactId = person != null ? person.Id : Guid.Empty;

        var dealIds = new List<Guid>();
        if (deal != null)
            dealIds.Add(deal.Id);
        if (company != null)
        {
            var companyId = company.Id;
            dealIds.AddRange(db.DealSet
                .Where(d => d.Company != null && d.Company.Id == companyId)
                .Select(d => d.Id)
                .ToList());
        }
        dealIds = dealIds.Distinct().ToList();

        return db.ActivitySet.Where(x =>
            (x.Deal != null && dealIds.Contains(x.Deal.Id))
            || (x.Contact != null && x.Contact.Id == contactId));
    }

    public static IQueryable<Activity> OfContact(IQueryable<Activity> set, AppDatabase db, Contact contact)
    {
        if (contact == null)
            return set.Where(x => false);
        var contactId = contact.Id;
        var dealIds = db.DealSet.Where(d => d.Contact != null && d.Contact.Id == contactId).Select(d => d.Id).ToList();
        return set.Where(x => (x.Deal != null && dealIds.Contains(x.Deal.Id)) || (x.Contact != null && x.Contact.Id == contactId));
    }

    public static string ComposeActivityName(string baseName, Deal deal, Contact contact)
    {
        var b = (baseName ?? "").Trim();

        string who = null;
        try
        {

            who = ContactLabel(contact)
                ?? ContactLabel(deal?.Contact)
                ?? (DealQualification.IsInquiry(deal) ? NullIfBlank(deal.Name) : null);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"ComposeActivityName: could not determine who activity '{b}' belongs to — {ex.Message}");
            return b;
        }

        if (string.IsNullOrEmpty(who))
            return b;

        if (b.IndexOf(who, StringComparison.OrdinalIgnoreCase) >= 0)
            return b;

        var composed = string.IsNullOrEmpty(b) ? who : $"{b} - {who}";

        const int maxLength = 140;
        if (composed.Length > maxLength)
        {
            var room = maxLength - who.Length - 4;
            composed = room > 8 ? $"{b.Substring(0, room)}… - {who}" : who;
        }

        return composed;
    }

    private static string ContactLabel(Contact c)
    {
        if (c == null)
            return null;
        var label = $"{c.Name} {c.Surname}".Trim();
        return string.IsNullOrWhiteSpace(label) ? null : label;
    }

    internal static string NullIfBlank(string s) => string.IsNullOrWhiteSpace(s) ? null : s;

    internal static bool CancelQuietly(AppDatabase db, Activity a, string why)
    {
        if (a.ActivityState != ActivityState.NEW && a.ActivityState != ActivityState.AI)
            return false;
        AiOwnership.Release(db, a, why, save: false);
        if (!a.CanChangeState(ActivityState.CANCEL))
            return false;
        a.ActivityState = ActivityState.CANCEL;
        a.WaitingForPreviousActivity = false;
        return true;
    }

    internal static bool IsCancelled(Activity a) =>
        a != null && a.ActivityState == ActivityState.CANCEL;

    internal static bool SkipBecauseCancelled(Activity activity, string what)
    {
        if (!IsCancelled(activity))
            return false;

        App.Log.Info($"{what}: activity '{activity?.Name}' is CANCELLED — skipping. A cancelled activity is treated as deleted and never becomes evidence.");
        return true;
    }

    internal static string Truncate(string s, int max)
        => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s.Substring(0, max) + "…");

    internal static Dictionary<string, string> ParseJsonObject(string answer)
    {
        if (string.IsNullOrWhiteSpace(answer)) return null;

        int start = answer.IndexOf('{');
        int end = answer.LastIndexOf('}');
        if (start < 0 || end <= start) return null;

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(answer.Substring(start, end - start + 1));
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return null;

            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                switch (p.Value.ValueKind)
                {
                    case System.Text.Json.JsonValueKind.String:
                        result[p.Name] = p.Value.GetString() ?? "";
                        break;
                    case System.Text.Json.JsonValueKind.Number:
                        result[p.Name] = p.Value.GetRawText();
                        break;
                    case System.Text.Json.JsonValueKind.True:
                        result[p.Name] = "true";
                        break;
                    case System.Text.Json.JsonValueKind.False:
                        result[p.Name] = "false";
                        break;

                }
            }
            return result;
        }
        catch (Exception ex)
        {
            App.Log.Warning($"ParseJsonObject: the model's answer is not valid JSON ({ex.Message}).");
            return null;
        }
    }

    internal static AppUser SafeAssignedTo(Activity a)
    {
        if (a == null)
            return null;

        try { return a.AssignedTo; }
        catch (NullReferenceException) { return null; }
    }

    public static string NewCompanyOf(Activity activity)
    {
        if (activity == null)
            return "";

        try
        {
            var prop = activity.GetType().GetProperty("NewCompany");
            return (prop?.GetValue(activity) as string ?? "").Trim();
        }
        catch (Exception ex) when (ex is NullReferenceException || ex is System.Reflection.TargetInvocationException)
        {
            return "";
        }
    }

    public static bool IsAiRunning(Activity activity) => ActivityStatus.IsAiRunning(activity);
    public static bool IsAiStale(Activity activity) => ActivityStatus.IsAiStale(activity);
    public static bool HasRealError(AppDatabase db, Activity activity) => ActivityStatus.HasRealError(db, activity);

    public static bool HasNotice(Activity activity)
        => ActivityStatus.HasNotice(activity) || ProductFamilyUtils.DescribePendingFamilySwitch(activity) != null;

    public static string DescribeActivityStatus(AppDatabase db, Activity activity)
    {
        var status = ActivityStatus.DescribeActivityStatus(db, activity);
        return !string.IsNullOrEmpty(status) ? status : (ProductFamilyUtils.DescribePendingFamilySwitch(activity) ?? "");
    }

    internal static string SummaryOf(AppDatabase db, Activity call) => ActivityEvidence.SummaryOf(db, call);

    public static bool ShowsSummaryField(Activity activity) =>
        activity != null
        && (!string.IsNullOrEmpty(activity.ActivitySummary)
            || (CallEvidenceRunner.IsCall(activity) && activity.ActivityState != ActivityState.NEW
                && activity.ActivityState != ActivityState.AI
                && activity.ActivityState != ActivityState.CANCEL));

    public static bool IsDocumentTemplate(DefaultActivity template) =>
        template != null && (template.Type == ActivityType.Document || StepRunner.IsDocumentStep(template));

    public static bool MayCreateByHand(ActivityType type) =>
        type != null && type != ActivityType.Document && !(type.Code ?? "").StartsWith("DELETE");

    public static string RefusalToCreateByHand(ActivityType type, DefaultActivity template) =>
        type == ActivityType.Document || IsDocumentTemplate(template) ? App.Translations.Activities.DocumentIsNotActivity : null;

    public static List<DefaultActivity> FavoriteTemplates(AppDatabase db, IQueryable<DefaultActivity> templates, Deal deal, Product product)
    {
        if (db == null || templates == null)
            return new List<DefaultActivity>();

        try
        {
            product ??= deal?.Product;
            var favorites = templates.Where(t => t.Favorite && !t.Archived).ToList()
                .Where(t => t.DefaultActivityState != ActivityState.SEND && !IsDocumentTemplate(t))
                .ToList();
            if (favorites.Count == 0)
                return favorites;
            if (product == null)
                return favorites.OrderBy(t => t.Name).ToList();

            var branches = ProductFamilyUtils.HasChildren(db, product);

            int Scope(DefaultActivity t)
            {
                var own = t.Product;
                if (own == null) return 3;
                if (own.Id == product.Id) return 0;
                if (ProductFamilyUtils.IsAncestorOrSelf(own, product)) return 1;
                if (branches && ProductFamilyUtils.IsStrictDescendant(product, own)) return 2;
                return -1;
            }

            return favorites
                .Select(t => new { Template = t, Scope = Scope(t) })
                .Where(x => x.Scope >= 0)
                .OrderBy(x => x.Scope).ThenBy(x => x.Template.Name)
                .Select(x => x.Template)
                .ToList();
        }
        catch (Exception ex)
        {

            App.Log.Warning($"ActivityUtils.FavoriteTemplates: deal '{deal?.Name}' - {ex.Message}");
            return new List<DefaultActivity>();
        }
    }

    public static IQueryable<DefaultActivity> FavoriteTemplateOptions(AppDatabase db, IBusinessContext ctx, Deal deal, Product product)
        => FavoriteTemplates(db, db == null ? null : Scope.Steps(db.DefaultActivitySet, db, ctx), deal, product).AsQueryable();

    public static bool HasFavorites(AppDatabase db, IBusinessContext ctx, Deal deal, Product product)
        => FavoriteTemplates(db, db == null ? null : Scope.Steps(db.DefaultActivitySet, db, ctx), deal, product).Count > 0;
}
