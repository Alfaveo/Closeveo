namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

public static class CalendarInvite
{

    internal const string OutputContract =
        "OUTPUT FORMAT - return ONLY a JSON object, no other text, no code fences:\n"
        + "{\"subject\": \"the title of the calendar event\", \"note\": \"the text of the invitation\"}\n"
        + "subject is one line. note is plain text (no HTML, no markdown), paragraphs separated by an empty line.";

    private const int MaxSubjectLength = 200;
    private const int MaxNoteLength = 2000;

    public static string FullName(Contact contact) =>
        contact == null ? "" : $"{(contact.Name ?? "").Trim()} {(contact.Surname ?? "").Trim()}".Trim();

    private static string FirstName(string fullName)
    {
        var parts = (fullName ?? "").Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? "" : parts[0];
    }

    public static string SubjectOf(Activity activity) =>
        activity == null ? ""
        : !string.IsNullOrWhiteSpace(activity.CalendarSubject) ? activity.CalendarSubject.Trim()
        : activity.Name ?? "";

    public static List<Contact> AttendeesOf(Activity activity)
    {
        var list = new List<Contact>();
        if (activity == null)
            return list;
        try
        {
            foreach (var c in activity.Attendees ?? Enumerable.Empty<Contact>())
                if (c != null && !list.Any(x => x.Id == c.Id))
                    list.Add(c);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"CalendarInvite.AttendeesOf: the attendees of activity '{activity.Name}' could not be read: {ex.Message}");
        }
        return list;
    }

    public static (string Email, string Name) MainPerson(Activity activity)
    {
        if (!string.IsNullOrWhiteSpace(activity?.Contact?.Email))
            return (activity.Contact.Email.Trim(), FullName(activity.Contact));
        if (!string.IsNullOrWhiteSpace(activity?.Deal?.Contact?.Email))
            return (activity.Deal.Contact.Email.Trim(), FullName(activity.Deal.Contact));
        return (null, null);
    }

    public static List<(string Email, string Name)> CustomerAttendees(Activity activity)
    {
        var result = new List<(string Email, string Name)>();
        var main = MainPerson(activity);
        if (!string.IsNullOrWhiteSpace(main.Email))
            result.Add((main.Email, main.Name ?? ""));
        foreach (var c in AttendeesOf(activity))
        {
            var email = (c.Email ?? "").Trim();
            if (email.Length > 0 && !result.Any(r => string.Equals(r.Email, email, StringComparison.OrdinalIgnoreCase)))
                result.Add((email, FullName(c)));
        }
        return result;
    }

    public static (string Html, string Text) Body(Activity activity)
    {
        var note = (activity?.CalendarNote ?? "").Replace("\r", "").Trim();
        if (note.Length == 0)
            return ("", "");
        var paragraphs = note.Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToList();
        try
        {
            var rendered = AppTemplates.MarkdownToHtml.Render(new TemplateObject.MarkdownToHtml { Content = note });
            if (!string.IsNullOrWhiteSpace(rendered))
                return (rendered.Trim(), string.Join("\n\n", paragraphs));
        }
        catch (Exception ex)
        {
            App.Log.Warning($"CalendarInvite.Body: the invitation text of '{activity.Name}' was not rendered as Markdown ({ex.Message}), sent as plain paragraphs.");
        }
        var html = new StringBuilder();
        foreach (var p in paragraphs)
            html.Append("<p>").Append(string.Join("<br>", p.Split('\n').Select(l => Encode(l.Trim())))).Append("</p>");
        return (html.ToString(), string.Join("\n\n", paragraphs));
    }

    private static string Encode(string s) =>
        (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    public static bool NeedsDraft(Activity activity) =>
        activity != null && activity.Type == ActivityType.Meeting
        && (string.IsNullOrWhiteSpace(activity.CalendarSubject) || string.IsNullOrWhiteSpace(activity.CalendarNote));

    public sealed class DraftResult
    {
        public bool Success;
        public string Message;
    }

    public static DraftResult Draft(AppDatabase db, Activity activity, bool overwrite)
    {
        if (activity == null || activity.Type != ActivityType.Meeting)
            return new DraftResult { Success = false, Message = App.Translations.Calendar.InviteOnlyMeeting };

        try
        {
            var product = activity.Product ?? activity.Deal?.Product;
            var setting = PromptLookup.Require(db, DefaultPromptFor.CALENDAR_INVITE, product, "the calendar invitation");
            var raw = ActivityAi.RunPromptTracked(db, activity, setting, BuildInput(db, activity), OutputContract, "the calendar invitation");
            var json = ActivityUtils.ParseJsonObject(raw ?? "");
            var subject = Clean(json != null && json.TryGetValue("subject", out var s) ? s : null, MaxSubjectLength, singleLine: true);
            var note = Clean(json != null && json.TryGetValue("note", out var n) ? n : null, MaxNoteLength, singleLine: false);
            if (subject.Length == 0)
                throw new BusinessException(Texts.Format(App.Translations.Calendar.InviteNoTitle, ActivityUtils.Truncate((raw ?? "").Trim(), 200)));

            if (overwrite || string.IsNullOrWhiteSpace(activity.CalendarSubject))
                activity.CalendarSubject = subject;
            if (overwrite || string.IsNullOrWhiteSpace(activity.CalendarNote))
                activity.CalendarNote = note;
            App.Log.Info($"CalendarInvite: drafted the invitation of '{activity.Name}': '{activity.CalendarSubject}'.");
            return new DraftResult { Success = true, Message = "" };
        }
        catch (Exception ex)
        {
            App.Log.Warning($"CalendarInvite: the invitation of '{activity.Name}' was not drafted: {ex.Message}");
            if (string.IsNullOrWhiteSpace(activity.CalendarSubject))
                activity.CalendarSubject = FallbackSubject(activity);
            return new DraftResult { Success = false, Message = Texts.Format(App.Translations.Calendar.InviteNotDrafted, ex.Message) };
        }
    }

    public static string FallbackSubject(Activity activity)
    {
        var topic = new[] { activity?.Deal?.Name, activity?.Deal?.Company?.Name, activity?.Contact?.Company?.Name }
            .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim();
        var names = CustomerAttendees(activity).Select(a => FirstName(a.Name))
            .Concat(new[] { FirstName(ActivityUtils.SafeAssignedTo(activity)?.Name) })
            .Concat(RecordTeam.Of(activity).Select(u => FirstName(u.Name)))
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (string.IsNullOrWhiteSpace(topic))
            return "";
        var people = string.Join(" & ", names);
        return people.Length > 0 ? $"{topic} - {people}" : topic;
    }

    private static string Clean(string value, int max, bool singleLine)
    {

        var text = Regex.Replace(Regex.Replace((value ?? "").Replace("\r", ""), "<[^>]+>", ""), "[ \t]*—[ \t]*", " - ")
            .Trim();
        text = System.Net.WebUtility.HtmlDecode(text);
        if (singleLine)
            text = string.Join(" ", text.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));
        else
            text = Regex.Replace(text, "\n{3,}", "\n\n");
        return text.Length > max ? text.Substring(0, max).Trim() : text;
    }

    internal static string BuildInput(AppDatabase db, Activity activity)
    {
        var sb = new StringBuilder();
        var owner = ActivityUtils.SafeAssignedTo(activity);
        sb.AppendLine("MEETING");
        sb.AppendLine($"Internal name: {activity.Name}");
        if (activity.DefaultActivity != null)
            sb.AppendLine($"Step of the sales process: {activity.DefaultActivity.Name}");
        if (activity.PlannedTo.HasValue)
            sb.AppendLine($"When: {activity.PlannedTo.Value.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)}");
        var product = activity.Product ?? activity.Deal?.Product;
        if (product != null)
            sb.AppendLine($"Our product: {product.Name}");
        if (activity.Deal != null)
            sb.AppendLine($"Deal: {activity.Deal.Name}");
        var company = activity.Deal?.Company?.Name ?? activity.Contact?.Company?.Name;
        if (!string.IsNullOrWhiteSpace(company))
            sb.AppendLine($"Customer company: {company}");

        sb.AppendLine();
        sb.AppendLine("PEOPLE");
        foreach (var a in CustomerAttendees(activity))
            sb.AppendLine($"Customer: {(string.IsNullOrWhiteSpace(a.Name) ? a.Email : a.Name)}");
        if (owner != null)
            sb.AppendLine($"Our side (organizer): {owner.Name}");
        foreach (var u in RecordTeam.Of(activity))
            sb.AppendLine($"Our side: {u.Name}");

        var script = ActivityUtils.Truncate(ActivityEvidence.PlainText(activity.Description ?? "").Trim(), 3000);
        if (!string.IsNullOrWhiteSpace(script))
        {
            sb.AppendLine();
            sb.AppendLine("INTERNAL SCRIPT OF THE MEETING (for the rep, never quote it)");
            sb.AppendLine(script);
        }

        var prev = activity.PreviousActivity;
        var summary = prev == null ? null : ActivityEvidence.SummaryOf(db, prev);
        if (!string.IsNullOrWhiteSpace(summary))
        {
            sb.AppendLine();
            sb.AppendLine($"SUMMARY OF THE PREVIOUS CALL ({prev.Name})");
            sb.AppendLine(ActivityUtils.Truncate(ActivityEvidence.PlainText(summary).Trim(), 4000));
        }
        return sb.ToString();
    }

    public static string[] OurDomains(AppDatabase db) =>
        db.AppUserSet
            .Select(u => new { u.Email, u.MicrosoftEmail, u.GoogleEmail })
            .ToArray()
            .SelectMany(u => new[] { u.Email, u.MicrosoftEmail, u.GoogleEmail })
            .Where(e => !string.IsNullOrWhiteSpace(e) && e.Contains('@'))
            .Select(e => e.Substring(e.IndexOf('@') + 1).Trim().ToLowerInvariant())
            .Distinct()
            .ToArray();

    private static bool IsOurs(string email, string[] ourDomains) =>
        email.Contains('@') && ourDomains.Contains(email.Substring(email.IndexOf('@') + 1).Trim().ToLowerInvariant());

    private static Company CompanyOf(Activity activity) =>
        activity.Deal?.Company ?? activity.Contact?.Company ?? activity.Company;

    public static List<string> TakeParticipants(AppDatabase db, Activity activity, IEnumerable<(string Email, string Name)> participants,
        AppUser owner, string[] ourDomains)
    {
        var changes = new List<string>();
        if (activity == null || activity.Type != ActivityType.Meeting || participants == null)
            return changes;

        var assignee = ActivityUtils.SafeAssignedTo(activity);
        var mainEmail = MainPerson(activity).Email;
        var attendees = AttendeesOf(activity);
        foreach (var (rawEmail, name) in participants)
        {
            var email = (rawEmail ?? "").Trim();
            if (email.Length == 0 || string.Equals(email, mainEmail, StringComparison.OrdinalIgnoreCase))
                continue;

            if (IsOurs(email, ourDomains))
            {
                var lower = email.ToLowerInvariant();
                var user = db.AppUserSet.FirstOrDefault(u => u.Email.ToLower() == lower || u.MicrosoftEmail.ToLower() == lower || u.GoogleEmail.ToLower() == lower);
                if (user != null && (assignee == null || user.Id != assignee.Id) && RecordTeam.Add(activity, user))
                    changes.Add($"+team {user.Name}");
                continue;
            }

            var contact = InquiryUtils.FindContactByEmail(db, email);
            if (contact == null)
            {
                var company = CompanyOf(activity);
                var creator = owner ?? assignee;
                if (company == null || creator == null)
                {
                    App.Log.Info($"CalendarInvite: participant <{email}> of '{activity.Name}' is not in the CRM and the meeting has no company - not added.");
                    continue;
                }
                var (first, surname) = InquiryUtils.SplitPersonName(string.IsNullOrWhiteSpace(name) ? "" : name.Trim());
                contact = db.ContactSet.Add(new Contact
                {
                    Name = first ?? "",
                    Surname = surname ?? "",
                    Email = email,
                    Company = company,
                    Owner = creator,
                });
                changes.Add($"+contact {FullName(contact)} <{email}> of {company.Name}");
            }
            if (attendees.Any(c => c.Id == contact.Id) || (activity.Contact != null && activity.Contact.Id == contact.Id))
                continue;
            activity.Attendees.Add(contact);
            attendees.Add(contact);
            changes.Add($"+attendee {FullName(contact)}");
        }
        return changes;
    }
}
