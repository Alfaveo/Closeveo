namespace Closeveo;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;

internal static class PublicBooking
{

    internal sealed class Query
    {
        public string Meeting = "";
        public string Slug = "";
        public string Type = "";
        public string Tz = "";
        public string Day = "";
        public string Lang = "";
        public string Start = "";
        public string Name = "";
        public string Email = "";
        public string Phone = "";
        public string Company = "";
        public string Note = "";
        public string Return = "";
        public string Reschedule = "";
    }

    internal static string Pick(string primary, string fallback) =>
        !string.IsNullOrWhiteSpace(primary) ? primary : (fallback ?? "");

    internal static bool IsValidEmail(string email) =>
        !string.IsNullOrWhiteSpace(email) && LooksLikeEmail(email.Trim());

    internal static bool RequiresField(AppDatabase db, string meeting, string slug, string type, string field)
    {
        try
        {
            var host = Resolve(db, slug, type, meeting);
            var mt = host?.Type;
            if (mt == null) return false;
            return field switch
            {
                "phone" => mt.RequirePhone,
                "company" => mt.RequireCompany,
                "note" => mt.RequireNote,
                _ => false,
            };
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal sealed class Host
    {
        public string Slug = "";
        public AppUser Owner;
        public Tenant Tenant;
        public Product Product;
        public List<MeetingType> Types = new List<MeetingType>();

        public MeetingType Type;
        public bool NeedsChoice => Type == null && Types.Count > 1;
    }

    private const string StartFormat = "yyyyMMdd'T'HHmm'Z'";
    private const string DayFormat = "yyyy-MM-dd";
    private const int DaysShown = 14;
    private const int MaxPerEmailPerHour = 3;
    private const int MaxPerHostPerHour = 20;

    private static readonly object Gate = new object();

    private static readonly ConcurrentDictionary<Guid, (DateTime At, List<CalendarBusyEvent> Events)> CalendarCache =
        new ConcurrentDictionary<Guid, (DateTime, List<CalendarBusyEvent>)>();

    internal static Host Resolve(AppDatabase db, Query q) =>
        Resolve(db, q?.Slug, q?.Type, q?.Meeting);

    internal static Host Resolve(AppDatabase db, string slug, string typeSlug, string meetingSlug = null)
    {
        var m = (meetingSlug ?? "").Trim().ToLowerInvariant();
        if (m.Length > 0)
        {
            var matched = db.MeetingTypeSet.Where(t => t.Slug == m && t.Active).Take(2).ToList();
            if (matched.Count > 1)
            {
                App.Log.Warning($"Public booking: the meeting address '{m}' belongs to more than one active meeting type - it opens nothing.");
                return null;
            }
            if (matched.Count == 1)
            {
                var mt = matched[0];
                var owner = mt.User ?? mt.Product?.Owner;
                var tenant = mt.Tenant ?? mt.Product?.Tenant ?? mt.User?.BookingTenant ?? mt.User?.HomeTenant ?? mt.User?.CurrentTenant;
                if (owner == null || tenant == null)
                {
                    App.Log.Warning($"Public booking: meeting '{m}' has no owner or company - it opens nothing.");
                    return null;
                }
                if (!ModuleCatalog.IsOnFor(db, tenant, BookingSettings.ModuleCode))
                {
                    App.Log.Info($"Public booking: meeting '{m}' exists, but its company has the booking module off.");
                    return null;
                }
                return new Host
                {
                    Slug = "",
                    Owner = owner,
                    Tenant = tenant,
                    Product = mt.Product,
                    Types = new List<MeetingType> { mt },
                    Type = mt,
                };
            }
            return null;
        }

        var s = (slug ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0) return null;

        Host host = null;
        var users = db.AppUserSet.Where(u => u.BookingSlug == s).Take(2).ToList();
        var products = db.ProductSet.Where(p => p.BookingSlug == s).Take(2).ToList();
        if (users.Count + products.Count > 1)
        {
            App.Log.Warning($"Public booking: the address '{s}' belongs to more than one person or product - it opens nothing.");
            return null;
        }
        if (users.Count == 1)
        {
            var user = users[0];
            host = new Host { Slug = s, Owner = user, Tenant = user.BookingTenant };
            host.Types = Scope.OfTenant(db, host.Tenant, db.MeetingTypeSet).Where(t => t.User == user && t.Active).ToList();
        }
        else if (products.Count == 1)
        {
            var product = products[0];
            if (product.Owner == null) return null;
            host = new Host { Slug = s, Owner = product.Owner, Tenant = product.Tenant, Product = product };
            host.Types = Scope.OfTenant(db, host.Tenant, db.MeetingTypeSet).Where(t => t.Product == product && t.Active).ToList();
        }
        if (host == null) return null;

        if (host.Tenant == null)
        {
            App.Log.Warning($"Public booking: the address '{s}' has no company - it opens nothing (save the address again).");
            return null;
        }
        if (!ModuleCatalog.IsOnFor(db, host.Tenant, BookingSettings.ModuleCode))
        {
            App.Log.Info($"Public booking: the address '{s}' exists, but its company has the booking module off.");
            return null;
        }

        host.Types = host.Types.OrderBy(t => t.Name).ToList();
        var wanted = (typeSlug ?? "").Trim().ToLowerInvariant();
        if (wanted.Length > 0)
            host.Type = host.Types.FirstOrDefault(t => (t.Slug ?? "").Trim().ToLowerInvariant() == wanted);
        if (host.Type == null && host.Types.Count == 1)
            host.Type = host.Types[0];
        return host;
    }

    internal static SlotFinder.Request TimeOf(AppDatabase db, AppUser owner, Tenant tenant, out string error) =>
        RequestOf(db, new Host { Owner = owner, Tenant = tenant }, null, out error);

    internal static DateTime ToUtcTime(DateTime serverLocal) => ToUtc(serverLocal);
    internal static DateTime ToServerTime(DateTime utc) => ToServerLocal(utc);

    private static int I(long? value) => (int)(value ?? 0);

    private static int DurationOf(MeetingType type) => type != null && I(type.DurationMinutes) > 0 ? I(type.DurationMinutes) : 30;

    private static TimeZoneInfo HostZone(Host host) =>
        SlotFinder.Zone(host.Owner.TimeZone, SlotFinder.Zone(host.Tenant?.TimeZone));

    private static DateTime ToUtc(DateTime serverLocal) =>
        DateTime.SpecifyKind(serverLocal, DateTimeKind.Local).ToUniversalTime();

    private static DateTime ToServerLocal(DateTime utc) =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime();

    private static SlotFinder.Request RequestOf(AppDatabase db, Host host, Booking ignore, out string error)
    {
        error = null;
        var owner = host.Owner;
        var type = host.Type;
        var nowUtc = DateTime.UtcNow;
        var maxDays = type != null && I(type.MaxDaysAhead) > 0 ? I(type.MaxDaysAhead) : 30;
        var fromLocal = DateTime.Now.Date.AddDays(-1);
        var toLocal = DateTime.Now.Date.AddDays(maxDays + 3);

        var windows = new List<SlotFinder.Window>();
        foreach (var rule in db.AvailabilityRuleSet.Where(r => r.User == owner).ToList())
        {
            var from = SlotFinder.ParseMinutes(rule.From);
            var to = SlotFinder.ParseMinutes(rule.To);
            var iso = I(rule.Weekday?.IsoNumber);
            if (iso < 1 || iso > 7 || from < 0 || to <= from) continue;
            windows.Add(new SlotFinder.Window { IsoDay = iso, FromMinute = from, ToMinute = to });
        }
        if (windows.Count == 0)
        {
            var off = (owner.DaysOff ?? new List<Weekday>()).Select(d => I(d.IsoNumber)).ToList();
            if (off.Count == 0) off = new List<int> { 6, 7 };
            windows = SlotFinder.DefaultAvailability(off, I(owner.CallingHoursFrom), I(owner.CallingHoursTo));
        }

        var busy = new List<SlotFinder.Busy>();

        var open = Scope.OfTenant(db, host.Tenant, db.ActivitySet)
            .Where(a => a.AssignedTo == owner && a.ActivityState == ActivityState.NEW
                && (a.Type == ActivityType.PhoneCall || a.Type == ActivityType.Meeting)
                && a.PlannedTo.HasValue && a.PlannedTo.Value >= fromLocal && a.PlannedTo.Value < toLocal)
            .ToList();
        var callEvents = new HashSet<string>(open
            .Where(a => a.Type == ActivityType.PhoneCall && !string.IsNullOrWhiteSpace(a.MeetingExternalEventId))
            .Select(a => a.MeetingExternalEventId));
        var ignoredActivity = ignore?.Activity?.Id;
        foreach (var a in open.Where(a => a.Type == ActivityType.Meeting && a.Id != ignoredActivity))
        {
            var end = a.PlannedEnd ?? a.PlannedTo.Value.AddMinutes(a.Duration > 0 ? (double)a.Duration : 30);
            busy.Add(new SlotFinder.Busy(ToUtc(a.PlannedTo.Value), ToUtc(end)) { Label = a.Name });
        }

        var provider = CalendarConnection.ProviderFor(owner);
        if (provider != null)
        {
            var events = CalendarEvents(db, owner, provider, fromLocal, toLocal, out var readError);
            if (events == null)
            {
                error = readError ?? "calendar unreadable";
                return null;
            }
            foreach (var e in events)
            {
                if (e.IsFree || e.IsCancelled || e.SelfDeclined) continue;
                if (e.ExternalEventId != null && callEvents.Contains(e.ExternalEventId)) continue;
                if (ignore != null && e.ExternalEventId != null && e.ExternalEventId == ignore.CalendarEventId) continue;
                var taken = e.IsAllDay
                    ? new SlotFinder.Busy(ToUtc(e.Start.Date), ToUtc(e.End.Date > e.Start.Date ? e.End.Date : e.Start.Date.AddDays(1)))
                    : new SlotFinder.Busy(ToUtc(e.Start), ToUtc(e.End));
                taken.Label = e.Subject;
                busy.Add(taken);
            }
        }

        var booked = new List<DateTime>();
        var since = nowUtc.AddDays(-1);
        var ignoredBooking = ignore?.Id;
        foreach (var b in Scope.OfTenant(db, host.Tenant, db.BookingSet)
            .Where(b => b.Owner == owner && b.Status == BookingStatus.CONFIRMED && b.EndUtc > since).ToList())
        {
            if (b.Id == ignoredBooking) continue;
            busy.Add(new SlotFinder.Busy(b.StartUtc, b.EndUtc));
            booked.Add(b.StartUtc);
        }

        return new SlotFinder.Request
        {
            NowUtc = nowUtc,
            HostZone = HostZone(host),
            Availability = windows,
            Busy = busy,
            BookedStartsUtc = booked,
            DurationMinutes = DurationOf(type),
            SlotStepMinutes = type != null ? I(type.SlotStepMinutes) : 30,
            BufferBeforeMinutes = type != null ? I(type.BufferBeforeMinutes) : 0,
            BufferAfterMinutes = type != null ? I(type.BufferAfterMinutes) : 0,
            MinNoticeMinutes = (type != null ? I(type.MinNoticeHours) : 4) * 60,
            MaxDaysAhead = maxDays,
            DailyLimit = type != null ? I(type.DailyLimit) : 0,
        };
    }

    private static List<CalendarBusyEvent> CalendarEvents(AppDatabase db, AppUser owner, ICalendarProvider provider,
        DateTime fromLocal, DateTime toLocal, out string error)
    {
        error = null;

        if (CalendarCache.TryGetValue(owner.Id, out var cached) && (DateTime.UtcNow - cached.At).TotalSeconds < 60
            && cached.Events.Count >= 0 && CacheCovers.TryGetValue(owner.Id, out var until) && until >= toLocal)
            return cached.Events;

        var events = provider.ListEvents(db, owner, fromLocal, toLocal, out error);
        if (events == null) return null;
        var list = events.ToList();
        CalendarCache[owner.Id] = (DateTime.UtcNow, list);
        CacheCovers[owner.Id] = toLocal;
        return list;
    }

    private static readonly ConcurrentDictionary<Guid, DateTime> CacheCovers = new ConcurrentDictionary<Guid, DateTime>();

    private static void ForgetCalendar(AppUser owner)
    {
        if (owner == null) return;
        CalendarCache.TryRemove(owner.Id, out _);
        CacheCovers.TryRemove(owner.Id, out _);
    }

    internal static string LangOf(string wanted, Host host)
    {
        var l = Two(wanted);
        if (l == null) l = Two(host?.Type?.Language);
        if (l == null) l = Two(host?.Tenant?.DefaultLanguage);
        if (l == null) l = UiLang();
        return l ?? "en";
    }

    private static string UiLang() => Two(CultureInfo.CurrentUICulture?.TwoLetterISOLanguageName);

    private static string Two(string code)
    {
        var c = (code ?? "").Trim().ToLowerInvariant();
        if (c.Length > 2) c = c.Substring(0, 2);
        if (c == "cz") c = "cs";
        return "en";
    }

    private static string OwnerLang(Tenant tenant, string fallback = null) =>
        Two(Texts.LanguageOf(tenant)?.ToString()) ?? Two(fallback) ?? UiLang() ?? "en";



    private static readonly string[] DaysEn = { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };
    private static string[] DaysCs => DaysEn;
    private static string[] DaysDe => DaysEn;
    private static readonly string[] MonthsEn = { "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" };
    private static readonly string[] MonthsFullEn = { "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December" };
    private static string[] MonthsFullCs => MonthsFullEn;
    private static string[] MonthsFullDe => MonthsFullEn;

    private static string MonthLabel(string lang, DateTime month)
    {
        var names = lang == "cs" ? MonthsFullCs : lang == "de" ? MonthsFullDe : MonthsFullEn;
        return $"{names[month.Month - 1]} {month.Year}";
    }

    private static string Initials(string name)
    {
        var parts = (name ?? "").Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "?";
        if (parts.Length == 1) return parts[0].Substring(0, Math.Min(2, parts[0].Length)).ToUpperInvariant();
        return (parts[0].Substring(0, 1) + parts[parts.Length - 1].Substring(0, 1)).ToUpperInvariant();
    }

    private static string VideoLabel(Host host)
    {
        if (host?.Type?.VideoConference == VideoConference.NONE) return "";
        if (host?.Type?.VideoConference == VideoConference.TEAMS) return "Microsoft Teams";
        if (host?.Type?.VideoConference == VideoConference.MEET) return "Google Meet";
        if (host?.Type?.VideoConference == VideoConference.ZOOM) return "Zoom";
        var provider = host?.Owner == null ? null : CalendarConnection.ProviderFor(host.Owner);
        if (provider == null) return "";
        var kind = VideoConferencing.For(host.Owner, provider.Provider);
        return kind == VideoConferencing.Kind.Teams ? "Microsoft Teams"
             : kind == VideoConferencing.Kind.Meet ? "Google Meet"
             : kind == VideoConferencing.Kind.Zoom ? "Zoom"
             : "";
    }

    private static string FactRow(string label, string value, bool bold = false) =>
        $"<div class=\"bk-fact\"><span class=\"bk-fact-lbl\">{H(label)}</span><span class=\"bk-fact-val{(bold ? " bk-fact-b" : "")}\">{H(value)}</span></div>";

    private static string DayLabel(string lang, DateTime day)
    {
        var iso = ((int)day.DayOfWeek + 6) % 7;
        if (lang == "cs") return $"{DaysCs[iso]} {day.Day}. {day.Month}.";
        if (lang == "de") return $"{DaysDe[iso]} {day.Day}.{day.Month}.";
        return $"{DaysEn[iso]} {day.Day} {MonthsEn[day.Month - 1]}";
    }

    private static string Time(DateTime t) => t.ToString("HH:mm", CultureInfo.InvariantCulture);

    private static string ZoneLabel(TimeZoneInfo zone, DateTime atUtc)
    {
        var offset = zone.GetUtcOffset(DateTime.SpecifyKind(atUtc, DateTimeKind.Utc));
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        var abs = offset.Duration();
        return $"{zone.Id} (UTC{sign}{abs.Hours:00}:{abs.Minutes:00})";
    }

    private static string TypeName(string lang, Host host) =>
        !string.IsNullOrWhiteSpace(host.Type?.Name) ? host.Type.Name.Trim() : "Meeting";

    internal static string FirstName(string fullName)
    {
        var parts = (fullName ?? "").Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? parts[0] : "";
    }

    internal static string MeetingTitle(string lang, string typeName, string visitorName, string hostName)
    {
        var title = (typeName ?? "").Trim();
        var v = FirstName(visitorName);
        var h = FirstName(hostName);
        var conj = lang == "cs" ? "a" : lang == "de" ? "und" : "&";
        var pair = v.Length > 0 && h.Length > 0 ? $"{v} {conj} {h}"
                 : v.Length > 0 ? v
                 : h;
        if (title.Length == 0) return pair;
        if (pair.Length == 0) return title;
        return $"{title}: {pair}";
    }

    private static string Qs(params (string Key, string Value)[] pairs)
    {
        var sb = new StringBuilder();
        foreach (var (key, value) in pairs)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            sb.Append(sb.Length == 0 ? '?' : '&').Append(key).Append('=').Append(Uri.EscapeDataString(value.Trim()));
        }
        return sb.ToString();
    }

    private static string CalendarLinkWithLang(Query q, string type, string day, string lang) => !string.IsNullOrWhiteSpace(q.Meeting)
        ? "/public/calendar" + Qs(
            ("meeting", q.Meeting), ("Tz", q.Tz), ("Lang", lang), ("Day", day), ("name", q.Name),
            ("email", q.Email), ("phone", q.Phone), ("company", q.Company), ("note", q.Note), ("Return", q.Return), ("Reschedule", q.Reschedule))
        : "/public/calendar" + Qs(
            ("Slug", q.Slug), ("Type", type), ("Tz", q.Tz), ("Lang", lang), ("Day", day), ("name", q.Name),
            ("email", q.Email), ("phone", q.Phone), ("company", q.Company), ("note", q.Note), ("Return", q.Return), ("Reschedule", q.Reschedule));

    private static string CalendarLink(Query q, string type, string day) => CalendarLinkWithLang(q, type, day, q.Lang);

    private static string BookLink(Query q, string type, DateTime startUtc, string lang) => !string.IsNullOrWhiteSpace(q.Meeting)
        ? "/public/calendar/book" + Qs(
            ("meeting", q.Meeting), ("Tz", q.Tz), ("Lang", lang),
            ("Start", startUtc.ToString(StartFormat, CultureInfo.InvariantCulture)), ("name", q.Name),
            ("email", q.Email), ("phone", q.Phone), ("company", q.Company), ("note", q.Note), ("Return", q.Return), ("Reschedule", q.Reschedule))
        : "/public/calendar/book" + Qs(
            ("Slug", q.Slug), ("Type", type), ("Tz", q.Tz), ("Lang", lang),
            ("Start", startUtc.ToString(StartFormat, CultureInfo.InvariantCulture)), ("name", q.Name),
            ("email", q.Email), ("phone", q.Phone), ("company", q.Company), ("note", q.Note), ("Return", q.Return), ("Reschedule", q.Reschedule));

    private static string ManageUrl(string token, string lang) =>
        OAuthState.InstanceBaseUrl() + "/public/calendar/booking" + Qs(("Token", token), ("Lang", lang));

    private static string H(string text) => WebUtility.HtmlEncode(text ?? "");

    private static string Box(string cls, string text) => $"<p class=\"bk-{cls}\">{H(text)}</p>";

    private static string ErrorCard(string text) => $"<div class=\"bk bk-narrow\"><div class=\"bk-pad\">{Box("error", text)}</div></div>";

    internal static string CalendarHtml(AppDatabase db, Query q)
    {
        try
        {
            var host = Resolve(db, q);
            var lang = LangOf(q.Lang, host);
            if (host == null)
                return ErrorCard("This booking page does not exist.");

            using (TenantRun.Enter(host.Tenant))
            {
                var sb = new StringBuilder();
                if (host.NeedsChoice)
                {
                    sb.Append("<div class=\"bk bk-narrow\"><div class=\"bk-pad\">");
                    sb.Append($"<div class=\"bk-host\"><span class=\"bk-avatar\">{H(Initials(host.Owner.Name))}</span><div><div class=\"bk-host-name\">{H(host.Owner.Name)}</div>");
                    if (!string.IsNullOrWhiteSpace(host.Tenant?.Name))
                        sb.Append($"<div class=\"bk-host-co\">{H(host.Tenant.Name)}</div>");
                    sb.Append("</div></div>");
                    sb.Append($"<h2 class=\"bk-title\">{H("Choose a meeting")}</h2>");
                    sb.Append("<div class=\"bk-types\">");
                    foreach (var t in host.Types)
                    {
                        var href = !string.IsNullOrWhiteSpace(t.Slug)
                            ? "/public/calendar" + Qs(("meeting", t.Slug), ("Tz", q.Tz), ("Lang", lang), ("name", q.Name), ("email", q.Email), ("phone", q.Phone), ("company", q.Company), ("note", q.Note), ("Return", q.Return))
                            : CalendarLinkWithLang(q, t.Slug, null, lang);
                        sb.Append($"<a class=\"bk-type\" href=\"{H(href)}\"><div class=\"bk-type-top\"><b>{H(t.Name)}</b><span class=\"bk-pill\">{DurationOf(t)} min</span></div>");
                        if (!string.IsNullOrWhiteSpace(t.Description)) sb.Append($"<small>{H(t.Description)}</small>");
                        sb.Append("</a>");
                    }
                    return sb.Append("</div></div></div>").ToString();
                }

                Booking old = null;
                if (!string.IsNullOrWhiteSpace(q.Reschedule))
                {
                    old = FindByToken(db, q.Reschedule);
                    if (old == null || old.Status != BookingStatus.CONFIRMED || old.Owner?.Id != host.Owner.Id
                    || old.Tenant?.Id != host.Tenant?.Id)
                        return "<div class=\"bk bk-narrow\"><div class=\"bk-pad\">" + Box("error", "This booking can no longer be changed.") + "</div></div>";
                }

                var request = RequestOf(db, host, old, out var error);
                if (request == null)
                {
                    App.Log.Warning($"Public booking: calendar of '{host.Owner.Name}' could not be read ({error}) - no slots offered.");
                    return "<div class=\"bk bk-narrow\"><div class=\"bk-pad\">" + Box("error", "Free times cannot be shown right now. Please try again later.") + "</div></div>";
                }

                var visitorZone = SlotFinder.Zone(q.Tz, request.HostZone);
                var slots = SlotFinder.Find(request, request.NowUtc, request.NowUtc.AddDays(request.MaxDaysAhead + 2));
                var byDay = SlotFinder.ByLocalDay(slots, visitorZone);
                var video = VideoLabel(host);
                var typeSlug = host.Type?.Slug ?? q.Type;

                if (byDay.Count == 0)
                {
                    sb.Append("<div class=\"bk bk-narrow\"><div class=\"bk-pad\">");
                    sb.Append($"<div class=\"bk-host\"><span class=\"bk-avatar\">{H(Initials(host.Owner.Name))}</span><div><div class=\"bk-host-name\">{H(host.Owner.Name)}</div></div></div>");
                    sb.Append($"<h2 class=\"bk-title\">{H(TypeName(lang, host))}</h2>");
                    sb.Append(Box("info", "No free times in the coming days."));
                    return sb.Append("</div></div>").ToString();
                }

                var allDays = byDay.Keys.OrderBy(d => d).ToList();
                var chosen = allDays[0];
                if (DateTime.TryParseExact(q.Day, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wantedDay)
                    && byDay.ContainsKey(wantedDay.Date))
                    chosen = wantedDay.Date;

                var chosenStr = chosen.ToString(DayFormat, CultureInfo.InvariantCulture);
                var monthStart = new DateTime(chosen.Year, chosen.Month, 1);
                var prevMonthLast = monthStart.AddDays(-1);
                var nextMonthFirst = monthStart.AddMonths(1);
                var prevTarget = allDays.Where(d => d <= prevMonthLast).Cast<DateTime?>().LastOrDefault();
                var nextTarget = allDays.Where(d => d >= nextMonthFirst).Cast<DateTime?>().FirstOrDefault();
                var todayLocal = TimeZoneInfo.ConvertTimeFromUtc(request.NowUtc, visitorZone).Date;

                sb.Append("<div class=\"bk bk-grid\">");

                sb.Append("<div class=\"bk-col bk-side\">");
                sb.Append($"<div class=\"bk-host\"><span class=\"bk-avatar\">{H(Initials(host.Owner.Name))}</span><div><div class=\"bk-host-name\">{H(host.Owner.Name)}</div>");
                if (!string.IsNullOrWhiteSpace(host.Tenant?.Name))
                    sb.Append($"<div class=\"bk-host-co\">{H(host.Tenant.Name)}</div>");
                sb.Append("</div></div>");
                sb.Append($"<h2 class=\"bk-title\">{H(TypeName(lang, host))}</h2>");
                if (!string.IsNullOrWhiteSpace(host.Type?.Description))
                    sb.Append($"<p class=\"bk-desc\">{H(host.Type.Description)}</p>");
                if (old != null)
                    sb.Append(Box("info", "Choose a new time for your meeting."));

                sb.Append("<div class=\"bk-facts\">");
                sb.Append(FactRow("Duration", $"{request.DurationMinutes} min", bold: true));
                if (!string.IsNullOrEmpty(video))
                    sb.Append(FactRow("Location", video, bold: true));
                sb.Append(FactRow("Time zone", ZoneLabel(visitorZone, byDay[chosen][0])));
                sb.Append("</div>");

                sb.Append("<div class=\"bk-langs\">");

                sb.Append($"<a class=\"bk-lang{(lang == "en" ? " bk-lang-on" : "")}\" href=\"{H(CalendarLinkWithLang(q, typeSlug, chosenStr, "en"))}\">EN</a>");
                sb.Append("</div>");
                sb.Append("</div>");

                sb.Append("<div class=\"bk-col bk-cal\">");
                sb.Append("<div class=\"bk-cal-head\">");
                sb.Append($"<div class=\"bk-cal-month\">{H(MonthLabel(lang, monthStart))}</div>");
                sb.Append("<div class=\"bk-cal-nav\">");
                if (prevTarget.HasValue)
                    sb.Append($"<a class=\"bk-nav-btn\" aria-label=\"Previous month\" href=\"{H(CalendarLink(q, typeSlug, prevTarget.Value.ToString(DayFormat, CultureInfo.InvariantCulture)))}\">&#8249;</a>");
                else
                    sb.Append("<span class=\"bk-nav-btn bk-nav-off\">&#8249;</span>");
                if (nextTarget.HasValue)
                    sb.Append($"<a class=\"bk-nav-btn\" aria-label=\"Next month\" href=\"{H(CalendarLink(q, typeSlug, nextTarget.Value.ToString(DayFormat, CultureInfo.InvariantCulture)))}\">&#8250;</a>");
                else
                    sb.Append("<span class=\"bk-nav-btn bk-nav-off\">&#8250;</span>");
                sb.Append("</div></div>");

                var wkHeaders = lang == "cs" ? DaysCs : lang == "de" ? DaysDe : DaysEn;
                sb.Append("<div class=\"bk-cal-wk\">");
                foreach (var w in wkHeaders)
                    sb.Append($"<span>{H(w)}</span>");
                sb.Append("</div>");

                sb.Append("<div class=\"bk-cal-days\">");
                var leading = ((int)monthStart.DayOfWeek + 6) % 7;
                for (int i = 0; i < leading; i++)
                    sb.Append("<span class=\"bk-cal-empty\"></span>");
                var daysInMonth = DateTime.DaysInMonth(monthStart.Year, monthStart.Month);
                for (int dNum = 1; dNum <= daysInMonth; dNum++)
                {
                    var d = new DateTime(monthStart.Year, monthStart.Month, dNum);
                    var isToday = d == todayLocal;
                    var dot = isToday ? "<i class=\"bk-today-dot\"></i>" : "";
                    if (byDay.ContainsKey(d))
                    {
                        var cls = d == chosen ? "bk-cal-day bk-on" : "bk-cal-day";
                        sb.Append($"<a class=\"{cls}\" href=\"{H(CalendarLink(q, typeSlug, d.ToString(DayFormat, CultureInfo.InvariantCulture)))}\">{dNum}{dot}</a>");
                    }
                    else
                    {
                        sb.Append($"<span class=\"bk-cal-off\">{dNum}{dot}</span>");
                    }
                }
                sb.Append("</div></div>");

                var daySlots = byDay[chosen];
                sb.Append("<div class=\"bk-col bk-times\">");
                sb.Append($"<div class=\"bk-times-head\"><span class=\"bk-times-day\">{H(DayLabel(lang, chosen))}</span><span class=\"bk-times-cnt\">{daySlots.Count}</span></div>");
                sb.Append("<div class=\"bk-slots\">");
                foreach (var slot in daySlots)
                {
                    var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(slot, DateTimeKind.Utc), visitorZone);
                    sb.Append($"<a class=\"bk-slot\" href=\"{H(BookLink(q, typeSlug, slot, lang))}\"><span class=\"bk-slot-dot\"></span>{Time(local)}</a>");
                }
                sb.Append("</div></div>");

                return sb.Append("</div>").ToString();
            }
        }
        catch (Exception ex)
        {
            App.Log.Error($"Public booking: the calendar page of '{q?.Slug}' failed: {ex}");
            var l = Two(q?.Lang) ?? UiLang() ?? "en";
            return ErrorCard("Free times cannot be shown right now.");
        }
    }

    private static string SummaryError(string text) => $"<div class=\"bk bk-plain bk-summary\">{Box("error", text)}</div>";

    internal static string SummaryHtml(AppDatabase db, Query q)
    {
        try
        {
            var host = Resolve(db, q);
            var lang = LangOf(q.Lang, host);
            if (host == null || host.NeedsChoice || !TryStart(q.Start, out var startUtc))
                return SummaryError("This time is not available.");

            var zone = SlotFinder.Zone(q.Tz, HostZone(host));
            var local = TimeZoneInfo.ConvertTimeFromUtc(startUtc, zone);
            var minutes = DurationOf(host.Type);
            var video = VideoLabel(host);
            var heading = !string.IsNullOrWhiteSpace(q.Name)
                ? MeetingTitle(lang, TypeName(lang, host), q.Name, host.Owner?.Name)
                : TypeName(lang, host);
            return "<div class=\"bk bk-plain bk-summary\">"
                + $"<div class=\"bk-host\"><span class=\"bk-avatar\">{H(Initials(host.Owner.Name))}</span><div><div class=\"bk-host-name\">{H(host.Owner.Name)}</div>"
                + (string.IsNullOrWhiteSpace(host.Tenant?.Name) ? "" : $"<div class=\"bk-host-co\">{H(host.Tenant.Name)}</div>")
                + "</div></div>"
                + $"<h2 class=\"bk-title\">{H(heading)}</h2>"
                + "<div class=\"bk-facts bk-facts-row\">"
                + FactRow("When", $"{DayLabel(lang, local.Date)} {local.Year}, {Time(local)} – {Time(local.AddMinutes(minutes))}", bold: true)
                + FactRow("Duration", $"{minutes} min")
                + (string.IsNullOrEmpty(video) ? "" : FactRow("Location", video))
                + FactRow("Time zone", ZoneLabel(zone, startUtc))
                + "</div></div>";
        }
        catch (Exception ex)
        {
            App.Log.Error($"Public booking: the summary of '{q?.Slug}' failed: {ex}");
            var l = Two(q?.Lang) ?? UiLang() ?? "en";
            return SummaryError("This time is not available.");
        }
    }

    internal static string BackHtml(AppDatabase db, Query q)
    {
        try
        {
            var host = Resolve(db, q);
            if (host == null || host.NeedsChoice || !TryStart(q.Start, out var startUtc))
                return "";
            var lang = LangOf(q.Lang, host);
            var local = TimeZoneInfo.ConvertTimeFromUtc(startUtc, SlotFinder.Zone(q.Tz, HostZone(host)));
            return $"<div class=\"bk bk-plain\"><a class=\"bk-btn-sec\" href=\"{H(CalendarLinkWithLang(q, host.Type?.Slug ?? q.Type, local.ToString(DayFormat, CultureInfo.InvariantCulture), lang))}\">"
                + $"&#8592; {H("Choose another time")}</a></div>";
        }
        catch (Exception ex)
        {
            App.Log.Error($"Public booking: the way back to the calendar of '{q?.Slug}' failed: {ex}");
            return "";
        }
    }

    private static bool TryStart(string text, out DateTime startUtc) =>
        DateTime.TryParseExact((text ?? "").Trim(), StartFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out startUtc);

    private static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string HashOf(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((token ?? "").Trim())));

    internal static Booking FindByToken(AppDatabase db, string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Trim().Length < 20) return null;
        var hash = HashOf(token);
        return db.BookingSet.Where(b => b.ManageTokenHash == hash).Take(1).ToList().FirstOrDefault();
    }

    private static string Cut(string text, int max)
    {
        var t = (text ?? "").Trim();
        return t.Length <= max ? t : t.Substring(0, max);
    }

    internal static string Create(AppDatabase db, IBusinessContext ctx, Query q, string note)
    {
        AmbientUser.Remember(ctx);
        var host = Resolve(db, q);
        var lang = LangOf(q.Lang, host);
        var gone = "This time is no longer free. Please choose another one.";
        if (host == null || host.NeedsChoice || !TryStart(q.Start, out var startUtc))
            throw new BusinessException(gone);

        using (TenantRun.Enter(host.Tenant))
        {
            Booking old = null;
            if (!string.IsNullOrWhiteSpace(q.Reschedule))
            {
                old = FindByToken(db, q.Reschedule);
                if (old == null || old.Status != BookingStatus.CONFIRMED || old.Owner?.Id != host.Owner.Id
                    || old.Tenant?.Id != host.Tenant?.Id)
                    throw new BusinessException("This booking can no longer be changed.");
            }

            var name = Cut(old?.VisitorName ?? q.Name, 200);
            var email = Cut(old?.VisitorEmail ?? q.Email, 200).ToLowerInvariant();
            var phone = Cut(old?.VisitorPhone ?? q.Phone, 50);
            var company = Cut(old?.VisitorCompany ?? q.Company, 200);
            note = Cut(old != null ? old.Note : note, 2000);

            var known = old != null ? KnownVisitor.Read(db, host.Tenant, email) : KnownVisitor.Find(db, host.Tenant, email);
            var person = new KnownVisitor.Person
            {
                Name = Pick(name, known.Name),
                Phone = Pick(phone, known.Phone),
                Company = Pick(company, known.Company),
            };
            if (old == null)
            {
                var missing = new List<string>();
                if (person.Name.Length == 0) missing.Add("name");
                if (!LooksLikeEmail(email)) missing.Add("a valid e-mail");
                if (host.Type?.RequirePhone == true && person.Phone.Length == 0) missing.Add("phone");
                if (host.Type?.RequireCompany == true && person.Company.Length == 0) missing.Add("company");
                if (host.Type?.RequireNote == true && note.Length == 0) missing.Add("note");
                if (missing.Count > 0)
                    throw new BusinessException("Please fill in: "
                        + string.Join(", ", missing) + ".");
            }
            else if (!LooksLikeEmail(email))
            {
                throw new BusinessException("Please fill in a valid e-mail.");
            }

            var owner = host.Owner;
            var minutes = DurationOf(host.Type);
            var token = NewToken();
            Booking booking;

            lock (Gate)
            {
                if (old == null)
                {
                    var hourAgoUtc = DateTime.UtcNow.AddHours(-1);
                    var recent = Scope.OfTenant(db, host.Tenant, db.BookingSet).Where(b => b.Owner == owner && b.StartUtc > hourAgoUtc).ToList()
                        .Where(b => RecentlyCreated(b)).ToList();
                    if (recent.Count(b => b.VisitorEmail == email) >= MaxPerEmailPerHour || recent.Count >= MaxPerHostPerHour)
                    {
                        App.Log.Warning($"Public booking: too many bookings in an hour on '{host.Slug}' - refused.");
                        throw new BusinessException("Too many bookings. Please try again later.");
                    }
                }

                ForgetCalendar(owner);
                var request = RequestOf(db, host, old, out var error);
                if (request == null || !SlotFinder.IsBookable(request, startUtc))
                    throw new BusinessException(gone);

                booking = db.BookingSet.Add(new Booking
                {
                    StartUtc = startUtc,
                    EndUtc = startUtc.AddMinutes(minutes),
                    VisitorTimeZone = Cut(q.Tz, 100),
                    VisitorName = name,
                    VisitorEmail = email,
                    VisitorPhone = phone,
                    VisitorCompany = company,
                    Note = note,
                    Language = lang,
                    Source = host.Slug,
                    ManageTokenHash = HashOf(token),
                    CalendarEventId = "",
                    CalendarUid = "",
                    OnlineUrl = "",
                    CancelReason = "",
                    MeetingType = host.Type,
                    Owner = owner,
                    Product = host.Product,
                    Status = BookingStatus.CONFIRMED,
                    RescheduledFrom = old,
                    Tenant = host.Tenant,
                });
                if (old != null)
                {
                    old.Status = BookingStatus.RESCHEDULED;
                    booking.Activity = old.Activity;
                    booking.Deal = old.Deal;
                }
                db.SaveChanges();
            }

            var manageUrl = ManageUrl(token, lang);
            var invited = WriteCalendarEvent(db, host, booking, old, lang, manageUrl);
            if (string.IsNullOrWhiteSpace(booking.CalendarUid))
                booking.CalendarUid = "booking-" + booking.Id;
            db.SaveChanges();
            ForgetCalendar(owner);

            var crmLang = OwnerLang(host.Tenant, lang);
            var info = new MeetingBookingUtils.BookingInfo
            {
                Start = ToServerLocal(booking.StartUtc),
                End = ToServerLocal(booking.EndUtc),
                Uid = booking.CalendarUid,
                OnlineUrl = booking.OnlineUrl,
                EventTitle = MeetingTitle(crmLang, TypeName(crmLang, host), person.Name, owner?.Name),
                Note = NoteBlock(booking, host, person),
                Heading = Texts.In(host.Tenant, () => App.Translations.Booking.FromWeb),
            };

            try
            {
                if (old != null)
                {
                    var moved = MeetingBookingUtils.ApplyReschedule(db, old.CalendarUid, info);
                    if (moved != null) MeetingBookingUtils.NotifyInboundOnDormantDeal(db, moved, moved.Deal);
                }
                else
                {
                    var setting = host.Type?.InquirySource;
                    if (setting == null)
                    {
                        setting = UserUtils.GetOrCreateInquirySource(db, "Booking / " + host.Slug);
                        if (setting.DefaultUser == null)
                        {
                            setting.DefaultUser = owner;
                            db.SaveChanges();
                        }
                    }
                    var placed = BookingIntake.Place(db, new BookingIntake.Request
                    {
                        Name = Pick(person.Name, email),
                        Email = email,
                        Phone = person.Phone,
                        CompanyName = LooksLikeWeb(person.Company) ? "" : person.Company,
                        CompanyWeb = LooksLikeWeb(person.Company) ? person.Company : "",
                        Source = "Booking / " + host.Slug,
                        SourceDetail = host.Type?.Name ?? "",
                        Note = info.Note,
                        Setting = setting,
                        Owner = owner,
                        Product = host.Product ?? host.Type?.Product,
                        Booking = info,
                        Origin = "Public booking",
                    });
                    booking.Deal = placed.Deal;
                    booking.Activity = placed.Activity;
                    db.SaveChanges();
                    SmartActivityEngine.OnCustomerBooked(db, placed.Activity);
                }
            }
            catch (Exception ex)
            {

                App.Log.Error($"Public booking: booking {booking.Id} on '{host.Slug}' is saved but was not filed in the CRM: {ex}");
            }

            Notify(db, host, booking, old, person, lang, manageUrl, invited);

            var back = ReturnUrl(host.Tenant, q.Return, booking);
            return back ?? manageUrl + "&Done=1";
        }
    }

    private static bool RecentlyCreated(Booking b)
    {

        var created = b.DateCreated;
        return created > DateTime.UtcNow.AddHours(-1) || created > DateTime.Now.AddHours(-1);
    }

    private static bool LooksLikeEmail(string email)
    {
        var at = email.IndexOf('@');
        return at > 0 && email.IndexOf('.', at) > at + 1 && !email.EndsWith(".") && !email.Contains(' ');
    }

    private static bool LooksLikeWeb(string text) =>
        !string.IsNullOrWhiteSpace(text) && !text.Contains(' ') && text.Contains('.');

    private static string NoteBlock(Booking b, Host host, KnownVisitor.Person person)
    {
        var sb = new StringBuilder();
        sb.Append("Name: ").Append(person.Name).Append('\n');
        sb.Append("E-mail: ").Append(b.VisitorEmail).Append('\n');
        if (!string.IsNullOrWhiteSpace(person.Phone)) sb.Append("Phone: ").Append(person.Phone).Append('\n');
        if (!string.IsNullOrWhiteSpace(person.Company)) sb.Append("Company: ").Append(person.Company).Append('\n');
        sb.Append("Meeting: ").Append(TypeName("en", host)).Append('\n');
        sb.Append("Date: ").Append(ToServerLocal(b.StartUtc).ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture)).Append('\n');
        if (!string.IsNullOrWhiteSpace(b.OnlineUrl)) sb.Append("Link: ").Append(b.OnlineUrl).Append('\n');
        if (!string.IsNullOrWhiteSpace(b.Note)) sb.Append("Note: ").Append(b.Note).Append('\n');
        return sb.ToString().TrimEnd();
    }

    private static bool WriteCalendarEvent(AppDatabase db, Host host, Booking booking, Booking old, string lang, string manageUrl)
    {
        var owner = host.Owner;
        try
        {
            var provider = CalendarConnection.ProviderFor(owner);
            if (provider == null || !CalendarConnection.OutboundEnabled(provider.Provider))
                return false;

            var kind = host.Type?.VideoConference == VideoConference.NONE
                ? VideoConferencing.Kind.None
                : VideoConferencing.For(owner, provider.Provider);
            var manage = "Change or cancel the meeting";
            var noteHtml = string.IsNullOrWhiteSpace(booking.Note) ? "" : $"<p>{H(booking.Note)}</p>";
            var draft = new CalendarEventDraft
            {
                Subject = MeetingTitle(lang, TypeName(lang, host), booking.VisitorName, owner?.Name),
                Start = ToServerLocal(booking.StartUtc),
                End = ToServerLocal(booking.EndUtc),
                BodyHtml = noteHtml + $"<p><a href=\"{H(manageUrl)}\">{H(manage)}</a></p>",
                BodyText = (string.IsNullOrWhiteSpace(booking.Note) ? "" : booking.Note + "\n\n") + manage + ": " + manageUrl,
                Attendees = new List<(string Email, string Name)> { (booking.VisitorEmail, booking.VisitorName) },
                CreateOnlineMeeting = kind == VideoConferencing.Kind.Teams || kind == VideoConferencing.Kind.Meet,
                CategoryName = "CRM",
            };

            var moving = old != null && !string.IsNullOrWhiteSpace(old.CalendarEventId);
            var result = moving
                ? provider.UpdateEvent(db, owner, old.CalendarEventId, draft)
                : provider.CreateEvent(db, owner, draft);
            if (result == null || !result.Success)
            {
                App.Log.Error($"Public booking: the calendar event of booking {booking.Id} could not be written: "
                    + $"{result?.ErrorCode} {result?.ErrorMessage}");
                return false;
            }

            booking.CalendarEventId = result.Ref?.ExternalEventId ?? (moving ? old.CalendarEventId : "") ?? "";
            booking.CalendarUid = result.Ref?.ICalUid ?? (moving ? old.CalendarUid : "") ?? "";
            booking.OnlineUrl = result.Ref?.JoinUrl ?? (moving ? old.OnlineUrl : "") ?? "";
            return true;
        }
        catch (Exception ex)
        {
            App.Log.Error($"Public booking: the calendar event of booking {booking.Id} failed: {ex}");
            return false;
        }
    }

    private static void Notify(AppDatabase db, Host host, Booking booking, Booking old, KnownVisitor.Person person, string lang, string manageUrl, bool invited)
    {
        try
        {
            var owner = host.Owner;
            var when = ToServerLocal(booking.StartUtc).ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture);
            var ownerLang = OwnerLang(host.Tenant, lang);
            var ownerMeetingTitle = MeetingTitle(ownerLang, TypeName(ownerLang, host), person.Name, owner?.Name);
            var subject = (old != null
                    ? "Booking moved"
                    : "New booking")
                + $": {ownerMeetingTitle}, {when}";
            var body = $"<p><b>{H(ownerMeetingTitle)}</b>, {H(when)}</p>"
                + $"<p>{H(Pick(person.Name, booking.VisitorEmail))}, {H(booking.VisitorEmail)}"
                + (string.IsNullOrWhiteSpace(person.Phone) ? "" : ", " + H(person.Phone))
                + (string.IsNullOrWhiteSpace(person.Company) ? "" : ", " + H(person.Company)) + "</p>"
                + (!string.IsNullOrWhiteSpace(booking.VisitorName) ? "" : "<p>" + H("The visitor was not asked for what Closeveo already knows about this e-mail; those details come from Closeveo.") + "</p>")
                + (string.IsNullOrWhiteSpace(booking.Note) ? "" : $"<p>{H(booking.Note)}</p>")
                + (invited ? "" : "<p>" + H("The meeting is not in your calendar: no calendar is connected or writing to it is off.") + "</p>");
            if (!string.IsNullOrWhiteSpace(owner.Email))
                MailQueueUtils.EnqueueNotification(db, owner.Email, subject, body);

            if (!invited)
            {
                var zone = SlotFinder.Zone(booking.VisitorTimeZone, HostZone(host));
                var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(booking.StartUtc, DateTimeKind.Utc), zone);
                var visitorTitle = MeetingTitle(lang, TypeName(lang, host), booking.VisitorName, owner?.Name);
                var visitorSubject = "Your meeting is booked"
                    + $": {visitorTitle} ({DayLabel(lang, local.Date)} {Time(local)})";
                var visitorBody = $"<p><b>{H(visitorTitle)}</b> · {H(owner.Name)}</p>"
                    + $"<p>{H(DayLabel(lang, local.Date))} {local.Year}, {Time(local)} ({H(ZoneLabel(zone, booking.StartUtc))})</p>"
                    + $"<p><a href=\"{H(manageUrl)}\">{H("Change or cancel the meeting")}</a></p>";
                MailQueueUtils.EnqueueNotification(db, booking.VisitorEmail, visitorSubject, visitorBody);
            }
            db.SaveChanges();
        }
        catch (Exception ex)
        {
            App.Log.Error($"Public booking: the notice of booking {booking.Id} failed: {ex}");
        }
    }

    private static string ReturnUrl(Tenant tenant, string wanted, Booking booking)
    {
        var url = (wanted ?? "").Trim();
        if (url.Length == 0 || tenant == null) return null;
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            && !url.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase))
            return null;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var target) || target.UserInfo.Length > 0) return null;
        var allowed = (tenant.BookingReturnUrls ?? "").Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 8)
            .Any(line => Uri.TryCreate(line, UriKind.Absolute, out var prefix)
                && string.Equals(prefix.Scheme, target.Scheme, StringComparison.OrdinalIgnoreCase)
                && string.Equals(prefix.Host, target.Host, StringComparison.OrdinalIgnoreCase)
                && prefix.Port == target.Port
                && target.AbsolutePath.StartsWith(prefix.AbsolutePath, StringComparison.OrdinalIgnoreCase));
        if (!allowed) return null;
        return url + (url.Contains('?') ? "&" : "?") + "booking=ok&start="
            + booking.StartUtc.ToString(StartFormat, CultureInfo.InvariantCulture);
    }

    internal static string ManageHtml(AppDatabase db, string token, string wantedLang, string done)
    {
        try
        {
            var b = FindByToken(db, token);
            var lang = Two(wantedLang) ?? Two(b?.Language) ?? UiLang() ?? "en";
            if (b == null || b.Owner == null)
                return ErrorCard("This booking does not exist.");

            using (TenantRun.Enter(b.Tenant))
            {
                var hostZone = SlotFinder.Zone(b.Owner.TimeZone, SlotFinder.Zone(b.Tenant?.TimeZone));
                var zone = SlotFinder.Zone(b.VisitorTimeZone, hostZone);
                var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(b.StartUtc, DateTimeKind.Utc), zone);
                var end = local.AddMinutes((b.EndUtc - b.StartUtc).TotalMinutes);
                var typeName = !string.IsNullOrWhiteSpace(b.MeetingType?.Name) ? b.MeetingType.Name : "Meeting";
                var title = MeetingTitle(lang, typeName, b.VisitorName, b.Owner.Name);

                var sb = new StringBuilder("<div class=\"bk bk-narrow\"><div class=\"bk-pad\">");
                if (b.Status == BookingStatus.CANCELLED)
                    sb.Append(Box("info", "This meeting was cancelled."));
                else if (b.Status == BookingStatus.RESCHEDULED)
                    sb.Append(Box("info", "This meeting was moved to another time."));
                else if (!string.IsNullOrWhiteSpace(done))
                    sb.Append(Box("ok", "Your meeting is booked."));

                sb.Append($"<div class=\"bk-host\"><span class=\"bk-avatar\">{H(Initials(b.Owner.Name))}</span><div><div class=\"bk-host-name\">{H(b.Owner.Name)}</div>");
                if (!string.IsNullOrWhiteSpace(b.Tenant?.Name))
                    sb.Append($"<div class=\"bk-host-co\">{H(b.Tenant.Name)}</div>");
                sb.Append("</div></div>");
                sb.Append($"<h2 class=\"bk-title\">{H(title)}</h2>");
                sb.Append("<div class=\"bk-facts\">");
                sb.Append(FactRow("When", $"{DayLabel(lang, local.Date)} {local.Year}, {Time(local)} – {Time(end)}", bold: true));
                sb.Append(FactRow("Time zone", ZoneLabel(zone, b.StartUtc)));
                sb.Append("</div>");
                if (b.Status == BookingStatus.CONFIRMED && !string.IsNullOrWhiteSpace(b.OnlineUrl))
                    sb.Append($"<p class=\"bk-join\"><a class=\"bk-btn-pri\" href=\"{H(b.OnlineUrl)}\">{H("Join the online meeting")} &#8599;</a></p>");

                if (b.Status == BookingStatus.CONFIRMED && b.StartUtc > DateTime.UtcNow)
                {
                    var meetingSlug = b.MeetingType?.Slug;
                    var slug = b.Product?.BookingSlug;
                    if (string.IsNullOrWhiteSpace(slug)) slug = b.Owner.BookingSlug;
                    sb.Append("<div class=\"bk-actions\">");
                    if (!string.IsNullOrWhiteSpace(meetingSlug))
                        sb.Append($"<a class=\"bk-btn-sec\" href=\"{H("/public/calendar" + Qs(("meeting", meetingSlug), ("Tz", b.VisitorTimeZone), ("Lang", lang), ("Reschedule", token)))}\">"
                            + $"{H("Move to another time")}</a>");
                    else if (!string.IsNullOrWhiteSpace(slug))
                        sb.Append($"<a class=\"bk-btn-sec\" href=\"{H("/public/calendar" + Qs(("Slug", slug), ("Tz", b.VisitorTimeZone), ("Lang", lang), ("Reschedule", token)))}\">"
                            + $"{H("Move to another time")}</a>");
                    sb.Append($"<a class=\"bk-btn-danger\" href=\"{H("/public/calendar/cancel" + Qs(("Token", token), ("Lang", lang)))}\">"
                        + $"{H("Cancel the meeting")}</a></div>");
                }
                return sb.Append("</div></div>").ToString();
            }
        }
        catch (Exception ex)
        {
            App.Log.Error($"Public booking: the page of a booking failed: {ex}");
            var l = Two(wantedLang) ?? UiLang() ?? "en";
            return ErrorCard("This booking cannot be shown right now.");
        }
    }

    internal static string Cancel(AppDatabase db, IBusinessContext ctx, string token, string wantedLang, string reason)
    {
        AmbientUser.Remember(ctx);
        var b = FindByToken(db, token);
        var lang = Two(wantedLang) ?? Two(b?.Language) ?? UiLang() ?? "en";
        if (b == null || b.Owner == null)
            throw new BusinessException("This booking does not exist.");

        using (TenantRun.Enter(b.Tenant))
        {
            if (b.Status == BookingStatus.CONFIRMED)
            {
                reason = Cut(reason, 500);
                b.Status = BookingStatus.CANCELLED;
                b.CancelReason = reason;
                db.SaveChanges();

                var owner = b.Owner;
                try
                {
                    var provider = CalendarConnection.ProviderFor(owner);
                    if (provider != null && CalendarConnection.OutboundEnabled(provider.Provider)
                        && !string.IsNullOrWhiteSpace(b.CalendarEventId))
                    {
                        var result = provider.DeleteEvent(db, owner, b.CalendarEventId, true, reason);
                        if (result != null && !result.Success && !result.NotFound)
                            App.Log.Error($"Public booking: the calendar event of cancelled booking {b.Id} could not be removed: "
                                + $"{result.ErrorCode} {result.ErrorMessage}");
                    }
                }
                catch (Exception ex)
                {
                    App.Log.Error($"Public booking: removing the calendar event of booking {b.Id} failed: {ex}");
                }
                ForgetCalendar(owner);

                try
                {
                    MeetingBookingUtils.ApplyCancellation(db, b.CalendarUid, reason);
                    var ownerLang = OwnerLang(b.Tenant, lang);
                    var who = Pick(Pick(b.VisitorName, KnownVisitor.Read(db, b.Tenant, b.VisitorEmail).Name), b.VisitorEmail);
                    var when = ToServerLocal(b.StartUtc).ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture);
                    if (!string.IsNullOrWhiteSpace(owner.Email))
                    {
                        MailQueueUtils.EnqueueNotification(db, owner.Email,
                            "Booking cancelled" + $": {who}, {when}",
                            $"<p>{H(who)}, {H(b.VisitorEmail)}</p>"
                            + (reason.Length == 0 ? "" : $"<p>{H(reason)}</p>"));
                        db.SaveChanges();
                    }
                }
                catch (Exception ex)
                {
                    App.Log.Error($"Public booking: booking {b.Id} is cancelled but the CRM side failed: {ex}");
                }
            }
            return ManageUrl(token, lang);
        }
    }

    internal const string Css = @"
.bk {
  --bk-bg: #ffffff;
  --bk-bg-soft: #f5f7f6;
  --bk-border: #dfe5e3;
  --bk-text: #131b1f;
  --bk-muted: #55626a;
  --bk-accent: #e9a23b;
  --bk-accent-ink: #131b1f;
  --bk-accent-soft: #fde8bf;
  --bk-avail-bg: #f2f5f4;
  --bk-avail-hover: #fde8bf;
  --bk-slot-dot: #1e6b4f;
  --bk-shadow: 0 10px 30px -8px rgba(19, 27, 31, 0.12), 0 2px 6px rgba(19, 27, 31, 0.05);
  --bk-ok-bg: #dcf1e4; --bk-ok-fg: #144d38;
  --bk-info-bg: #e6ebea; --bk-info-fg: #131b1f;
  --bk-err-bg: #f9d5ce; --bk-err-fg: #7a1f17;
  font-family: Figtree, Inter, system-ui, -apple-system, 'Segoe UI', sans-serif;
  color: var(--bk-text);
  background: var(--bk-bg);
  border: 1px solid var(--bk-border);
  border-radius: 16px;
  box-shadow: var(--bk-shadow);
  margin: 24px auto;
  overflow: hidden;
  box-sizing: border-box;
  line-height: 1.45;
}
@media (prefers-color-scheme: dark) {
  .bk {
    --bk-bg: #182227;
    --bk-bg-soft: #131b1f;
    --bk-border: #27353c;
    --bk-text: #e6ebea;
    --bk-muted: #9aa7ac;
    --bk-accent: #e9a23b;
    --bk-accent-ink: #131b1f;
    --bk-accent-soft: #3a2e1a;
    --bk-avail-bg: #202c32;
    --bk-avail-hover: #2d3c44;
    --bk-slot-dot: #2e9e74;
    --bk-shadow: 0 16px 40px -10px rgba(0, 0, 0, 0.55);
    --bk-ok-bg: #142e24; --bk-ok-fg: #a8e0c3;
    --bk-info-bg: #202c32; --bk-info-fg: #e6ebea;
    --bk-err-bg: #3d2220; --bk-err-fg: #f9d5ce;
  }
}
.bk * { box-sizing: border-box; }
.bk-grid { max-width: 960px; display: grid; grid-template-columns: 270px 1fr 224px; }
.bk-narrow { max-width: 640px; }
.bk-plain {

  --bk-text: var(--jv-surface-primary-primaryText); --bk-muted: var(--jv-surface-primary-secondaryText);
  --bk-bg-soft: transparent;
  margin: 0; background: none; border: none; border-radius: 0; box-shadow: none; overflow: visible;
}
.bk-pad { padding: 28px; }
.bk-col { padding: 26px 24px; }
.bk-side { border-right: 1px solid var(--bk-border); background: var(--bk-bg-soft); display: flex; flex-direction: column; }
.bk-cal { border-right: 1px solid var(--bk-border); }
.bk-times { display: flex; flex-direction: column; }
.bk-host { display: flex; align-items: center; gap: 12px; margin-bottom: 18px; }
.bk-avatar {
  width: 40px; height: 40px; border-radius: 50%; flex: 0 0 40px;
  background: var(--bk-accent); color: var(--bk-accent-ink);
  display: inline-flex; align-items: center; justify-content: center;
  font-weight: 700; font-size: 14px; letter-spacing: 0.02em;
}
.bk-host-name { font-weight: 600; font-size: 14px; color: var(--bk-text); }
.bk-host-co { font-size: 12px; color: var(--bk-muted); }
.bk-title { margin: 0 0 10px; font-size: 22px; font-weight: 700; letter-spacing: -0.015em; color: var(--bk-text); }
.bk-desc { margin: 0 0 18px; font-size: 14px; color: var(--bk-muted); white-space: pre-line; }
.bk-facts { display: flex; flex-direction: column; gap: 12px; margin: 16px 0 0; }
.bk-facts-row { flex-direction: row; flex-wrap: wrap; gap: 14px 24px; }
.bk-fact { display: flex; flex-direction: column; gap: 2px; }
.bk-fact-lbl { font-size: 11px; font-weight: 600; text-transform: uppercase; letter-spacing: 0.05em; color: var(--bk-muted); }
.bk-fact-val { font-size: 13.5px; color: var(--bk-text); }
.bk-fact-b { font-weight: 600; }
.bk-langs { margin-top: auto; padding-top: 22px; display: flex; gap: 6px; }
.bk-lang {
  font-size: 12px; font-weight: 600; padding: 4px 9px; border-radius: 6px;
  text-decoration: none; color: var(--bk-muted); border: 1px solid var(--bk-border);
  transition: border-color .15s, color .15s, background .15s;
}
.bk-lang:hover { border-color: var(--bk-accent); color: var(--bk-text); }
.bk-lang-on { background: var(--bk-accent-soft); border-color: var(--bk-accent); color: var(--bk-text); }
.bk-cal-head { display: flex; align-items: center; justify-content: space-between; margin-bottom: 18px; }
.bk-cal-month { font-size: 16px; font-weight: 700; color: var(--bk-text); }
.bk-cal-nav { display: flex; gap: 6px; }
.bk-nav-btn {
  width: 32px; height: 32px; border-radius: 8px; border: 1px solid var(--bk-border);
  display: inline-flex; align-items: center; justify-content: center;
  text-decoration: none; font-size: 18px; line-height: 1; color: var(--bk-text);
  background: var(--bk-bg); transition: border-color .15s, background .15s;
}
.bk-nav-btn:hover { border-color: var(--bk-accent); background: var(--bk-avail-hover); }
.bk-nav-off { opacity: 0.35; pointer-events: none; }
.bk-cal-wk {
  display: grid; grid-template-columns: repeat(7, 1fr); gap: 6px;
  margin-bottom: 8px; text-align: center;
  font-size: 11.5px; font-weight: 600; text-transform: uppercase; letter-spacing: 0.04em; color: var(--bk-muted);
}
.bk-cal-days { display: grid; grid-template-columns: repeat(7, 1fr); gap: 6px; }
.bk-cal-day, .bk-cal-off {
  position: relative; aspect-ratio: 1 / 1; min-height: 40px; border-radius: 10px;
  display: flex; align-items: center; justify-content: center;
  font-size: 14px; font-variant-numeric: tabular-nums; text-decoration: none;
}
.bk-cal-off { color: var(--bk-muted); opacity: 0.42; }
.bk-cal-day {
  background: var(--bk-avail-bg); color: var(--bk-text); font-weight: 600;
  border: 1px solid transparent; transition: border-color .15s, background .15s, transform .1s;
}
.bk-cal-day:hover { border-color: var(--bk-accent); background: var(--bk-avail-hover); }
.bk-cal-day.bk-on {
  background: var(--bk-accent); color: var(--bk-accent-ink); border-color: var(--bk-accent);
  font-weight: 700; box-shadow: 0 2px 8px rgba(233, 162, 59, 0.35);
}
.bk-today-dot {
  position: absolute; bottom: 5px; left: 50%; transform: translateX(-50%);
  width: 4px; height: 4px; border-radius: 50%; background: var(--bk-accent);
}
.bk-cal-day.bk-on .bk-today-dot { background: var(--bk-accent-ink); }
.bk-times-head { display: flex; align-items: center; justify-content: space-between; margin-bottom: 14px; }
.bk-times-day { font-size: 15px; font-weight: 700; color: var(--bk-text); }
.bk-times-cnt {
  font-size: 12px; font-weight: 600; padding: 2px 8px; border-radius: 999px;
  background: var(--bk-avail-bg); color: var(--bk-muted);
}
.bk-slots {
  display: flex; flex-direction: column; gap: 8px;
  max-height: 360px; overflow-y: auto; padding-right: 4px;
}
.bk-slot {
  display: flex; align-items: center; justify-content: center; gap: 8px;
  padding: 10px 14px; border-radius: 10px;
  border: 1px solid var(--bk-border); background: var(--bk-bg);
  color: var(--bk-text); text-decoration: none;
  font-size: 14px; font-weight: 600; font-variant-numeric: tabular-nums;
  transition: border-color .15s, background .15s, color .15s;
}
.bk-slot:hover { border-color: var(--bk-accent); background: var(--bk-accent-soft); }
.bk-slot-dot { width: 6px; height: 6px; border-radius: 50%; background: var(--bk-slot-dot); }
.bk-types { display: flex; flex-direction: column; gap: 10px; margin-top: 16px; }
.bk-type {
  display: flex; flex-direction: column; gap: 4px; padding: 16px 18px;
  border-radius: 12px; border: 1px solid var(--bk-border); background: var(--bk-bg-soft);
  text-decoration: none; color: var(--bk-text); transition: border-color .15s, background .15s;
}
.bk-type:hover { border-color: var(--bk-accent); background: var(--bk-accent-soft); }
.bk-type-top { display: flex; align-items: center; justify-content: space-between; gap: 12px; }
.bk-type small { color: var(--bk-muted); font-size: 13.5px; }
.bk-pill {
  font-size: 12px; font-weight: 600; padding: 3px 9px; border-radius: 999px;
  background: var(--bk-bg); border: 1px solid var(--bk-border); color: var(--bk-muted);
}
.bk-actions { display: flex; flex-wrap: wrap; gap: 10px; margin-top: 22px; }
.bk-join { margin: 20px 0 0; }
.bk-btn-pri, .bk-btn-sec, .bk-btn-danger {
  display: inline-flex; align-items: center; gap: 8px;
  padding: 10px 16px; border-radius: 10px; font-size: 14px; font-weight: 600;
  text-decoration: none; transition: opacity .15s, border-color .15s, background .15s;
}
.bk-btn-pri { background: var(--bk-accent); color: var(--bk-accent-ink); border: 1px solid var(--bk-accent); }
.bk-btn-pri .bk-ic { color: var(--bk-accent-ink); }
.bk-btn-pri:hover { opacity: 0.9; }
.bk-btn-sec { background: var(--bk-bg-soft); color: var(--bk-text); border: 1px solid var(--bk-border); }
.bk-btn-sec:hover { border-color: var(--bk-accent); }
.bk-btn-danger { background: var(--bk-err-bg); color: var(--bk-err-fg); border: 1px solid transparent; }
.bk-btn-danger:hover { border-color: var(--bk-err-fg); }
.bk-error, .bk-info, .bk-ok { padding: 12px 14px; border-radius: 10px; font-size: 14px; font-weight: 500; margin: 0 0 16px; }
.bk-info { background: var(--bk-info-bg); color: var(--bk-info-fg); }
.bk-error { background: var(--bk-err-bg); color: var(--bk-err-fg); }
.bk-ok { background: var(--bk-ok-bg); color: var(--bk-ok-fg); }
@media (max-width: 820px) {
  .bk-grid { grid-template-columns: 1fr; margin: 12px auto; }
  .bk-side, .bk-cal { border-right: none; border-bottom: 1px solid var(--bk-border); }
  .bk-slots { display: grid; grid-template-columns: repeat(3, 1fr); max-height: none; overflow: visible; }
}
";
}
