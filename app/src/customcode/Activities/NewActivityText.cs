namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

public static class NewActivityText
{
    private const int MaxText = 500;
    private const int MaxName = 200;
    private const int MaxMinutes = 12 * 60;

    internal const string Instructions =
@"You read one request of a sales rep and turn it into the fields of ONE planned activity in a CRM.
Return ONLY a JSON object, no other text, no code fences:
{""type"": ""Meeting"", ""name"": ""..."", ""date"": ""2026-10-14"", ""time"": ""10:00"", ""minutes"": 30, ""person"": ""..."", ""company"": ""...""}

- type: Meeting (a meeting, a visit, a demo, an online call such as Teams), PhoneCall (calling somebody), Task (work to
  be done), Note, OutgoingEmail (writing an e-mail).
- name: a short name of the activity in the language of the request, without the date, the time and the person.
- date: ISO date worked out from NOW (""tomorrow"", ""on Friday"", ""in a week""); a weekday means the next one to come.
  null when the request says no day.
- time: 24-hour HH:mm, null when the request says no time. ""in the afternoon"" or ""morning"" is not a time.
- minutes: the length, null when the request does not say it.
- person: the full name of the customer's person in the nominative (""with Casey Example"" = ""Casey Example""), null when none.
- company: the name of the customer's company in the nominative, null when none.
- Never invent a value the request does not contain: use null.";

    internal sealed class Request
    {
        public string Type = "Meeting";
        public string Name = "";
        public DateTime? Day;
        public TimeSpan? Time;
        public int? Minutes;
        public string Person = "";
        public string Company = "";
    }

    public sealed class Filled
    {
        public ActivityType Type;
        public string Name = "";
        public DateTime Start;
        public DateTime End;
        public Contact Contact;
        public Deal Deal;
        public Contact Attendee;

        public string Note = "";
    }

    public static bool Available(AppDatabase db) => Prompt(db) != null;

    private static PromptSetting Prompt(AppDatabase db)
    {
        try
        {
            var prompt = PromptLookup.Resolve(db, DefaultPromptFor.CALENDAR_INVITE, null);
            return prompt?.AIModel == null ? null : prompt;
        }
        catch (Exception ex)
        {
            App.Log.Warning($"NewActivityText: the model could not be looked up: {ex.Message}");
            return null;
        }
    }

    public static Filled Fill(AppDatabase db, IBusinessContext ctx, string text, AppUser assignee, Deal deal,
        Contact contact, out string error)
    {
        error = App.Translations.ActivityUi.FillFailed;
        text = (text ?? "").Trim();
        if (text.Length == 0)
            return null;
        var prompt = Prompt(db);
        if (prompt == null)
            return null;

        Request request;
        try
        {
            using (AiCostLedger.Label("New activity from a sentence"))
                request = Parse(AiService.Run(db, AiService.ResolveSpec(prompt), Instructions,
                    Input(ActivityUtils.Truncate(text, MaxText), DateTime.Now)));
        }
        catch (Exception ex)
        {
            App.Log.Warning($"NewActivityText: the sentence was not read: {ex.Message}");
            return null;
        }
        if (request == null)
            return null;

        error = null;
        var notes = new List<string>();
        var filled = new Filled
        {
            Type = ActivityType.AllEntries.First(t => t.Code == request.Type),
            Name = request.Name.Length > 0 ? request.Name : ActivityUtils.Truncate(text, MaxName),
            Contact = contact,
            Deal = deal,
        };
        if (deal == null && contact == null)
            FindCustomer(db, ctx, request, filled, notes);
        else
            FindColleagueOfCustomer(db, ctx, request, filled, deal?.Company ?? contact?.Company, notes);
        Plan(db, request, filled, assignee, notes);
        filled.Note = string.Join(" ", notes);
        return filled;
    }

    internal static string Input(string text, DateTime now) =>
        $"NOW: {now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} ({now.ToString("dddd", CultureInfo.InvariantCulture)})\n\nREQUEST:\n{text}";

    private static readonly string[] Types = { "Meeting", "PhoneCall", "Task", "Note", "OutgoingEmail" };

    internal static Request Parse(string raw)
    {
        var json = ActivityUtils.ParseJsonObject(raw ?? "");
        if (json == null)
            return null;
        string Value(string key)
        {
            var v = json.TryGetValue(key, out var s) ? (s ?? "").Trim() : "";
            return v.Equals("null", StringComparison.OrdinalIgnoreCase) ? "" : v;
        }

        var request = new Request
        {
            Name = ActivityUtils.Truncate(Value("name").Replace("\n", " "), MaxName),
            Person = Value("person"),
            Company = Value("company"),
            Type = Types.FirstOrDefault(t => t.Equals(Value("type"), StringComparison.OrdinalIgnoreCase)) ?? "Meeting",
        };
        if (DateTime.TryParseExact(Value("date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            request.Day = day;
        if (TimeSpan.TryParseExact(Value("time"), new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out var time))
            request.Time = time;
        if (int.TryParse(Value("minutes"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) && minutes > 0 && minutes <= MaxMinutes)
            request.Minutes = minutes;
        return request;
    }

    internal static List<T> Match<T>(IEnumerable<T> records, Func<T, string> nameOf, string wanted)
    {
        var words = Words(wanted);
        if (words.Count == 0)
            return new List<T>();
        var found = records.Select(r => (Record: r, Words: Words(nameOf(r)))).Where(r => words.All(r.Words.Contains)).ToList();
        var full = found.Where(r => r.Words.Count == words.Count).ToList();
        return (full.Count > 0 ? full : found).Select(r => r.Record).ToList();
    }

    private static HashSet<string> Words(string name) =>
        SiteDiscovery.Fold(name).Split(new[] { ' ', ',', '\t' }, StringSplitOptions.RemoveEmptyEntries).ToHashSet();

    private static void FindCustomer(AppDatabase db, IBusinessContext ctx, Request request, Filled filled, List<string> notes)
    {
        Company company = null;
        if (request.Company.Length > 0)
        {
            var companies = Match(Scope.Companies(db, ctx).Select(c => new { c.Id, c.Name }).ToList(), c => c.Name, request.Company);
            if (companies.Count == 1)
            {
                var id = companies[0].Id;
                company = Scope.Companies(db, ctx).First(c => c.Id == id);
            }
            else
                notes.Add(Missing(request.Company, companies.Count));
        }
        if (request.Person.Length > 0)
        {
            var people = Scope.Contacts(db, ctx);
            if (company != null)
            {
                var companyId = company.Id;
                people = people.Where(c => c.Company != null && c.Company.Id == companyId);
            }
            filled.Contact = Person(people, request.Person, notes);
        }

        company ??= filled.Contact?.Company;
        if (company == null && filled.Contact == null)
            return;
        var open = Scope.Deals(db, ctx).Where(d => d.DealStage != DealStage._7WON && d.DealStage != DealStage._9LOST && d.DealStage != DealStage._8MERGED);
        List<Deal> deals;
        if (company != null)
        {
            var companyId = company.Id;
            deals = open.Where(d => d.Company != null && d.Company.Id == companyId).Take(2).ToList();
        }
        else
        {
            var contactId = filled.Contact.Id;
            deals = open.Where(d => d.Contact != null && d.Contact.Id == contactId).Take(2).ToList();
        }
        if (deals.Count == 1)
            filled.Deal = deals[0];
        else if (deals.Count > 1)
            notes.Add(App.Translations.ActivityUi.FillMoreDeals);
    }

    private static void FindColleagueOfCustomer(AppDatabase db, IBusinessContext ctx, Request request, Filled filled, Company company, List<string> notes)
    {
        if (request.Person.Length == 0)
            return;
        var main = filled.Contact ?? filled.Deal?.Contact;
        if (main != null && Match(new[] { main }, CalendarInvite.FullName, request.Person).Count == 1)
            return;
        if (company == null)
        {
            notes.Add(Missing(request.Person, 0));
            return;
        }
        var companyId = company.Id;
        var person = Person(Scope.Contacts(db, ctx).Where(c => c.Company != null && c.Company.Id == companyId), request.Person, notes);
        if (person == null)
            return;
        if (filled.Type == ActivityType.Meeting)
            filled.Attendee = person;
        else
            filled.Contact = person;
    }

    private static Contact Person(IQueryable<Contact> people, string wanted, List<string> notes)
    {
        var found = Match(people.Select(c => new { c.Id, c.Name, c.Surname }).ToList(), c => c.Name + " " + c.Surname, wanted);
        if (found.Count != 1)
        {
            notes.Add(Missing(wanted, found.Count));
            return null;
        }
        var id = found[0].Id;
        return people.First(c => c.Id == id);
    }

    private static string Missing(string name, int found) =>
        Texts.Format(found == 0 ? App.Translations.ActivityUi.FillNotFound : App.Translations.ActivityUi.FillAmbiguous, name);

    private static void Plan(AppDatabase db, Request request, Filled filled, AppUser assignee, List<string> notes)
    {
        var minutes = request.Minutes ?? (filled.Type == ActivityType.PhoneCall ? 15 : 30);
        var now = DateTime.Now;
        var day = request.Day ?? (request.Time.HasValue ? now.Date : (DateTime?)null);

        if (request.Day == null && day.HasValue && day.Value + request.Time.Value < now)
            day = day.Value.AddDays(1);

        var past = day.HasValue && (request.Time.HasValue ? day.Value + request.Time.Value < now : day.Value < now.Date);
        if (past)
        {
            notes.Add(App.Translations.ActivityUi.FillPast);
            day = null;
        }
        if (day.HasValue && request.Time.HasValue)
            filled.Start = day.Value + request.Time.Value;
        else
        {
            filled.Start = FreeTime.StartOn(db, filled.Type, assignee, day, minutes);
            if (day.HasValue && filled.Start.Date != day.Value.Date)
                notes.Add(App.Translations.ActivityUi.FillDayFull);
        }
        filled.End = filled.Start.AddMinutes(minutes);
    }
}
