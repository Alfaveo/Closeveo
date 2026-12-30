namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class RecordTeam
{

    public static List<AppUser> Of(Deal deal) => deal == null ? new List<AppUser>() : Members(() => deal.Team, deal.Owner, $"deal '{deal.Name}'");

    public static List<AppUser> Of(Activity activity) => activity == null ? new List<AppUser>() : Members(() => activity.Team, ActivityUtils.SafeAssignedTo(activity), $"activity '{activity.Name}'");

    private static List<AppUser> Members(Func<ICollection<AppUser>> team, AppUser excluded, string what)
    {
        var list = new List<AppUser>();
        try
        {
            foreach (var u in team() ?? Enumerable.Empty<AppUser>())
                if (u != null && (excluded == null || u.Id != excluded.Id) && !list.Any(x => x.Id == u.Id))
                    list.Add(u);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"RecordTeam.Of: the team of {what} could not be read: {ex.Message}");
        }
        return list;
    }

    public static bool IsMember(Deal deal, IBusinessContext ctx) => IsMember(Of(deal), ctx);
    public static bool IsMember(Activity activity, IBusinessContext ctx) => IsMember(Of(activity), ctx);

    private static bool IsMember(List<AppUser> members, IBusinessContext ctx)
    {
        var account = ctx?.User;
        return account != null && members.Any(u => u.Account != null && u.Account.Id == account.Id);
    }

    public static bool Add(Deal deal, AppUser user) => deal != null && AddTo(deal.Team, user, deal.Owner);
    public static bool Add(Activity activity, AppUser user) => activity != null && AddTo(activity.Team, user, ActivityUtils.SafeAssignedTo(activity));

    private static bool AddTo(ICollection<AppUser> team, AppUser user, AppUser excluded)
    {
        if (team == null || user == null)
            return false;
        if (excluded != null && excluded.Id == user.Id)
            return false;
        if (team.Any(u => u != null && u.Id == user.Id))
            return false;
        team.Add(user);
        return true;
    }

    public static int InheritFromDeal(Activity activity)
    {
        if (activity?.Deal == null)
            return 0;
        var added = 0;
        try
        {
            foreach (var u in Of(activity.Deal))
                if (Add(activity, u))
                    added++;
        }
        catch (Exception ex)
        {
            App.Log.Warning($"RecordTeam.InheritFromDeal: activity '{activity.Name}': {ex.Message}");
        }
        return added;
    }

    public static string Describe(Deal deal) => Describe(Of(deal));
    public static string Describe(Activity activity) => Describe(Of(activity));
    private static string Describe(List<AppUser> members) => string.Join(", ", members.Select(u => (u.Name ?? "").Trim()).Where(n => n.Length > 0));

    public static List<(string Email, string Name)> CalendarAttendees(Activity activity)
    {
        var result = new List<(string Email, string Name)>();
        foreach (var u in Of(activity))
        {

            var email = (new[] { CalendarConnection.CalendarEmail(u), u.MicrosoftEmail, u.Email }
                .FirstOrDefault(a => !string.IsNullOrWhiteSpace(a)) ?? "").Trim();
            if (email.Length == 0 || result.Any(r => string.Equals(r.Email, email, StringComparison.OrdinalIgnoreCase)))
                continue;
            result.Add((email, (u.Name ?? "").Trim()));
        }
        return result;
    }
}
