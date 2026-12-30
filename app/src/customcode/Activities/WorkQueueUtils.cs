namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class WorkQueueUtils
{

    private const int DescribedWaitingRows = 25;

    private const int OverdueRecentDays = 7;

    private const int StreakWindowDays = 90;

    public enum Section
    {
        Today,
        Tomorrow,
        OverdueThisWeek,
        OverdueBacklog,
        Later,
        Waiting,
        NoDateOrNoStep,
    }

    public sealed class QueueItem
    {
        public Section Section;
        public string Title = "";

        public string Kind = "";

        public string Reason = "";

        public string ActionLabel = "";
        public string Url = "";
        public string Context = "";
        public DateTime? PlannedTo;
        public bool AllDay;
        public bool Overdue;
        public bool Stuck;

        public bool WaitingOnEngine;

        public bool AiRunning;

        public bool Important;

        public bool HighlightedDraft4h;
        public bool UrgentDraft24h;

        public bool InvitationToSend;
        public Guid? ActivityId;
    }

    public sealed class QueueModel
    {
        public DateTime ComputedAt;
        public string UserName = "";
        public List<QueueItem> Items = new List<QueueItem>();
        public int DoneToday;
        public int Overdue;
        public int AiWorking;

        public DateTime? OldestBacklog;

        public int ConversationsDone;
        public int EmailsSent;
        public int StepsClosed;

        public int StreakDays;
        public int BestStreakDays;

        public QueueItem FirstUpToday;

        public IEnumerable<QueueItem> Of(Section section) => Items.Where(i => i.Section == section);
        public int CountOf(Section section) => Items.Count(i => i.Section == section);
    }

    private sealed class Row
    {
        public Guid Id;
        public bool Important;
        public string Name = "";
        public bool IsNew;
        public bool IsAi;
        public ActivityType Type;
        public DateTime? PlannedTo;
        public bool PlannedToAllDay;
        public DateTime? AiStart;
        public DateTime? AiStop;
        public bool WaitingForPreviousActivity;
        public bool HasError;
        public bool HasSummary;
        public bool HasDescription;
        public bool EmailQueued;
        public DateTime DateCreated;
        public string DealName;
        public bool HasContact;
        public string ContactName;
        public string ContactSurname;
        public Guid? TemplateId;
        public Guid? ProductId;
        public Guid? DealProductId;

        public Guid? SourceProductId;
        public DefaultActivity Template;
    }

    private sealed class Lookups
    {
        public HashSet<Guid> PendingProposals = new HashSet<Guid>();
        public HashSet<Guid> InvitationsToSend = new HashSet<Guid>();
        public Dictionary<Guid, Activity> Described = new Dictionary<Guid, Activity>();
        public Dictionary<string, bool> EditionCache = new Dictionary<string, bool>();
        public Dictionary<Guid, Product> Products = new Dictionary<Guid, Product>();
    }

    public static QueueModel Compute(AppDatabase db, IBusinessContext ctx)
    {
        var now = DateTime.Now;
        var today = now.Date;
        var model = new QueueModel { ComputedAt = now };

        var me = db.AppUserSet.FirstOrDefault(u => u.Account == ctx.User);
        model.UserName = me?.Name ?? "";

        var rows = LoadOpenRows(db, ctx)
            .Where(r => r.Template == null
                     || (r.Template.StepOperation != StepOperation.AI_ASSESSMENT
                         && r.Template.StepOperation != StepOperation.PROPAGATE_DEAL_DESCRIPTION))
            .ToList();

        var lookups = new Lookups();
        var toDescribe = rows.Where(r => IsWaitingOnEngine(r)).Take(DescribedWaitingRows).Select(r => r.Id).ToList();
        if (toDescribe.Count > 0)
            lookups.Described = db.ActivitySet.Where(a => toDescribe.Contains(a.Id)).ToList().ToDictionary(a => a.Id);

        var commitmentIds = rows.Where(r => r.IsNew && r.Template != null && StepRunner.IsCommitmentsStep(r.Template))
            .Select(r => r.Id).ToList();
        if (commitmentIds.Count > 0)
            lookups.PendingProposals = new HashSet<Guid>(db.ActivityProposalSet
                .Where(p => p.Step != null && p.Status == ProposalStatus.PROPOSED && commitmentIds.Contains(p.Step.Id))
                .Select(p => p.Step.Id)
                .ToList());

        if (rows.Any(r => r.IsNew && r.Type == ActivityType.Meeting && r.PlannedTo >= now))
            lookups.InvitationsToSend = new HashSet<Guid>(CalendarPushStatus.InvitationsToSend(db, ctx));

        foreach (var row in rows)
            model.Items.Add(Classify(db, row, now, today, lookups));

        var drafts = MenuBadges.DealsWithDraft(db);
        var stalledDeals = VisibilityScope.MyDeals(db, ctx)
          .Where(d => d.DealStage != DealStage._0NONE && d.DealStage != DealStage._9LOST && d.DealStage != DealStage._7WON && d.DealStage != DealStage._8MERGED
                   && !d.Paused
                   && !d.Activities.Any(a => (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI)
                        && (a.StepVisibility == null || a.StepVisibility != StepVisibility.SYSTEM))

                   && !drafts.Contains(d.Id))
          .Select(d => new { d.Id, d.Name, ProductName = d.Product.Name })
          .ToArray();

        foreach (var deal in stalledDeals)
        {
            model.Items.Add(new QueueItem
            {
                Section = Section.NoDateOrNoStep,
                Title = SafeText(deal.Name),
                Kind = "Deal",
                Reason = App.Translations.Activities.QueueNoNextStep,
                Url = App.Urls.Pages.Deal_detail.Generate(deal.Id),
                Context = SafeText(deal.ProductName),
            });
        }

        var pauseEnds = VisibilityScope.MyDeals(db, ctx)
          .Where(d => d.Paused && d.DealStage != DealStage._8MERGED && d.PausedUntil != null && d.PausedUntil <= today)
          .Select(d => new { d.Id, d.Name, d.PausedUntil, ProductName = d.Product.Name })
          .ToArray();

        foreach (var deal in pauseEnds)
        {
            model.Items.Add(new QueueItem
            {
                Section = Section.Today,
                Title = SafeText(deal.Name),
                Kind = "Deal",
                Reason = App.Translations.Pause.QueuePauseEnds,
                Url = App.Urls.Pages.Deal_detail.Generate(deal.Id),
                Context = SafeText(deal.ProductName),
                AllDay = true,
                PlannedTo = deal.PausedUntil,
                Overdue = deal.PausedUntil < today,
            });
        }

        var stalledInquiries = VisibilityScope.MyDeals(db, ctx)
          .Where(d => d.DealStage == DealStage._0NONE
                   && !d.Activities.Any(a => (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI)
                        && (a.StepVisibility == null || a.StepVisibility != StepVisibility.SYSTEM))
                   && !drafts.Contains(d.Id))
          .Select(d => new { d.Id, d.Name, SourceName = d.InquirySource != null ? d.InquirySource.Name : "", ProductName = d.Product != null ? d.Product.Name : "" })
          .ToArray();

        foreach (var inquiry in stalledInquiries)
        {
            model.Items.Add(new QueueItem
            {
                Section = Section.NoDateOrNoStep,
                Title = SafeText(inquiry.Name),
                Kind = "Inquiry",
                Reason = App.Translations.Activities.QueueInquiryNoNextStep,
                Url = App.Urls.Pages.Deal_detail.Generate(inquiry.Id),
                Context = SafeText(!string.IsNullOrWhiteSpace(inquiry.SourceName) ? inquiry.SourceName : inquiry.ProductName),
            });
        }

        model.Overdue = model.Items.Count(i => i.Overdue);
        model.AiWorking = model.Items.Count(i => i.AiRunning);

        Sort(model);

        model.OldestBacklog = model.Of(Section.OverdueBacklog).Min(i => i.PlannedTo);

        var todayItems = model.Of(Section.Today).ToArray();
        model.FirstUpToday = todayItems.FirstOrDefault(i => !i.Overdue) ?? todayItems.FirstOrDefault();

        ComputeAchievements(db, ctx, model, today);

        return model;
    }

    private static List<Row> LoadOpenRows(AppDatabase db, IBusinessContext ctx)
    {

        var today = DateTime.Today;
        var open = VisibilityScope.MyActivities(db, ctx)
          .Where(a => a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI
                   || (a.AiStart.HasValue && !a.AiStop.HasValue))
          .Where(a => a.Deal == null || !a.Deal.Paused || (a.Deal.PausedUntil != null && a.Deal.PausedUntil <= today));

        var rows = open
          .Select(a => new
          {
              a.Id,
              a.Name,
              IsNew = a.ActivityState == ActivityState.NEW,
              IsAi = a.ActivityState == ActivityState.AI,
              TypeId = a.Type.Id,
              a.PlannedTo,
              a.PlannedToAllDay,
              a.AiStart,
              a.AiStop,
              a.WaitingForPreviousActivity,
              Important = a.Priority > 0,

              HasError = a.ErrorMessage != null && a.ErrorMessage != "",
              HasSummary = a.ActivitySummary != null && a.ActivitySummary != "",
              HasDescription = a.Description != null && a.Description != "",
              a.EmailQueued,
              a.DateCreated,
          })
          .ToList()
          .Select(a => new Row
          {
              Id = a.Id,
              Name = a.Name,
              IsNew = a.IsNew,
              IsAi = a.IsAi,
              Type = TypeById(a.TypeId),
              PlannedTo = a.PlannedTo,
              PlannedToAllDay = a.PlannedToAllDay,
              AiStart = a.AiStart,
              AiStop = a.AiStop,
              WaitingForPreviousActivity = a.WaitingForPreviousActivity,
              Important = a.Important,
              HasError = a.HasError,
              HasSummary = a.HasSummary,
              HasDescription = a.HasDescription,
              EmailQueued = a.EmailQueued,
              DateCreated = a.DateCreated,
          })
          .ToList();

        if (rows.Count == 0)
            return rows;

        var byId = rows.ToDictionary(r => r.Id);

        var ids = rows.Select(r => r.Id).ToList();
        open = db.ActivitySet.Where(a => ids.Contains(a.Id));

        foreach (var x in open.Where(a => a.Deal != null).Select(a => new { a.Id, a.Deal.Name }).ToList())
            if (byId.TryGetValue(x.Id, out var r)) r.DealName = x.Name;

        foreach (var x in open.Where(a => a.Deal != null && a.Deal.Product != null).Select(a => new { a.Id, ProductId = a.Deal.Product.Id }).ToList())
            if (byId.TryGetValue(x.Id, out var r)) r.DealProductId = x.ProductId;

        foreach (var x in open.Where(a => a.Deal != null && a.Deal.InquirySource != null && a.Deal.InquirySource.Product != null)
                     .Select(a => new { a.Id, ProductId = a.Deal.InquirySource.Product.Id }).ToList())
            if (byId.TryGetValue(x.Id, out var r)) r.SourceProductId = x.ProductId;

        foreach (var x in open.Where(a => a.Contact != null).Select(a => new { a.Id, a.Contact.Name, a.Contact.Surname }).ToList())
            if (byId.TryGetValue(x.Id, out var r)) { r.HasContact = true; r.ContactName = x.Name; r.ContactSurname = x.Surname; }

        foreach (var x in open.Where(a => a.Product != null).Select(a => new { a.Id, ProductId = a.Product.Id }).ToList())
            if (byId.TryGetValue(x.Id, out var r)) r.ProductId = x.ProductId;

        foreach (var x in open.Where(a => a.DefaultActivity != null).Select(a => new { a.Id, TemplateId = a.DefaultActivity.Id }).ToList())
            if (byId.TryGetValue(x.Id, out var r)) r.TemplateId = x.TemplateId;

        var templateIds = rows.Where(r => r.TemplateId.HasValue).Select(r => r.TemplateId.Value).Distinct().ToList();
        if (templateIds.Count > 0)
        {
            var templates = db.DefaultActivitySet.Where(t => templateIds.Contains(t.Id)).ToList().ToDictionary(t => t.Id);
            foreach (var r in rows)
                if (r.TemplateId.HasValue && templates.TryGetValue(r.TemplateId.Value, out var t)) r.Template = t;
        }

        return rows;
    }

    private static readonly ActivityType[] AllTypes =
    {
        ActivityType.PhoneCall, ActivityType.Meeting, ActivityType.OutgoingEmail, ActivityType.Task, ActivityType.Note,
        ActivityType.Generic, ActivityType.IncomingEmail, ActivityType.API, ActivityType.DELETE, ActivityType.File,
        ActivityType.Document,
    };

    private static ActivityType TypeById(Guid id) => AllTypes.FirstOrDefault(t => t.Id == id);

    private static bool IsAiRunning(Row row)
        => row.AiStart != null && row.AiStop == null
           && (DateTime.Now - row.AiStart.Value).TotalMinutes < ActivityStatus.AiStaleAfterMinutes;

    private static bool IsAiStale(Row row)
        => row.AiStart != null && row.AiStop == null
           && (DateTime.Now - row.AiStart.Value).TotalMinutes >= ActivityStatus.AiStaleAfterMinutes;

    private static bool IsWaitingOnEngine(Row row)
        => row.IsAi || row.WaitingForPreviousActivity || IsAiRunning(row) || IsAiStale(row);

    private static QueueItem Classify(AppDatabase db, Row activity, DateTime now, DateTime today, Lookups lookups)
    {
        var template = activity.Template;
        var type = activity.Type;

        var item = new QueueItem
        {
            Title = SafeText(activity.Name),
            Kind = DescribeKind(type),
            Url = App.Urls.Pages.Activity_detail.Generate(activity.Id),
            PlannedTo = activity.PlannedTo,
            AllDay = activity.PlannedToAllDay,
            Context = DescribeContext(activity),
            Important = activity.Important,
            ActivityId = activity.Id,
        };

        if (activity.IsNew && type == ActivityType.OutgoingEmail && activity.HasDescription && !activity.EmailQueued
            && !IsWaitingOnEngine(activity) && activity.DateCreated > DateTime.MinValue)
        {
            var draftAgeHours = (now - activity.DateCreated).TotalHours;
            if (draftAgeHours >= 24.0)
            {
                item.UrgentDraft24h = true;
                item.Important = true;
            }
            else if (draftAgeHours >= 4.0)
            {
                item.HighlightedDraft4h = true;
                item.Important = true;
            }
        }

        if (IsWaitingOnEngine(activity))
        {
            item.WaitingOnEngine = true;
            item.AiRunning = IsAiRunning(activity);

            Activity full;
            var describeWaiting = lookups.Described.TryGetValue(activity.Id, out full);
            var status = describeWaiting ? ActivityStatus.DescribeActivityStatus(db, full) : "";

            item.Stuck = IsAiStale(activity)
                      || (describeWaiting && string.IsNullOrEmpty(status) && activity.HasError);

            item.Reason = !string.IsNullOrEmpty(status)
              ? status
              : (describeWaiting ? App.Translations.MyDay.WaitingSystem : App.Translations.MyDay.WaitingSystemOpen);
            item.ActionLabel = item.Stuck ? App.Translations.MyDay.ActOpenRetry : "";

            if (!IsConversation(type) || !activity.PlannedTo.HasValue)
            {
                item.Section = Section.Waiting;
                return item;
            }
        }

        item.Overdue = activity.PlannedTo.HasValue && activity.PlannedTo.Value < now;

        var ready = DescribeReadyForYou(db, activity, template, type, lookups);
        if (ready != null)
        {
            item.Reason = ready.Item1;
            item.ActionLabel = ready.Item2;
        }
        if (item.UrgentDraft24h)
        {
            item.Reason = "Not sent to customer (> 24 h)";
            item.ActionLabel = App.Translations.MyDay.ActReviewSend;
        }
        else if (item.HighlightedDraft4h)
        {
            item.Reason = "Waiting to send (> 4 h)";
            item.ActionLabel = App.Translations.MyDay.ActReviewSend;
        }
        if (!item.Stuck && lookups.InvitationsToSend.Contains(activity.Id))
        {
            item.InvitationToSend = true;
            item.Reason = App.Translations.MyDay.InvitationNotSent;
            item.ActionLabel = App.Translations.MyDay.ActSendInvitation;
        }

        if (activity.PlannedTo.HasValue && activity.PlannedTo.Value.Date == today)
        {
            item.Section = Section.Today;
            return item;
        }

        if (activity.PlannedTo.HasValue && activity.PlannedTo.Value.Date == today.AddDays(1))
        {
            item.Section = Section.Tomorrow;
            return item;
        }

        if (activity.PlannedTo.HasValue && activity.PlannedTo.Value.Date < today)
        {
            item.Section = activity.PlannedTo.Value.Date >= today.AddDays(-OverdueRecentDays)
              ? Section.OverdueThisWeek
              : Section.OverdueBacklog;
            return item;
        }

        if (!activity.PlannedTo.HasValue)
        {
            item.Section = Section.NoDateOrNoStep;
            if (string.IsNullOrEmpty(item.Reason)) item.Reason = App.Translations.Activities.QueueNoDate;
            return item;
        }

        item.Section = Section.Later;
        return item;
    }

    private static Tuple<string, string> DescribeReadyForYou(AppDatabase db, Row activity, DefaultActivity template,
      ActivityType type, Lookups lookups)
    {
        if (!activity.IsNew)
            return null;

        if (template != null && StepRunner.IsAssessmentStep(template) && activity.HasSummary)
            return Tuple.Create(App.Translations.MyDay.ReadyAssessment, App.Translations.MyDay.ActReadClose);

        if (template != null && StepRunner.IsCommitmentsStep(template))
        {
            if (lookups.PendingProposals.Contains(activity.Id))
                return Tuple.Create(App.Translations.MyDay.ReadyProposals, App.Translations.MyDay.ActConfirmDismiss);
            if (activity.HasSummary)
                return Tuple.Create(App.Translations.MyDay.ReadyDecided, App.Translations.MyDay.ActClose);
        }

        if (type == ActivityType.Task
            && CallEvidenceRunner.IsMissingRecordingTaskName(activity.Name))
            return Tuple.Create(App.Translations.MyDay.ReadyMissingEvidence, App.Translations.MyDay.ActAddNotes);

        if (type == ActivityType.OutgoingEmail && activity.HasDescription)
            return Tuple.Create(App.Translations.MyDay.ReadyDraft, App.Translations.MyDay.ActReviewSend);

        if (NeedsEdition(db, activity, template, lookups))
            return Tuple.Create(App.Translations.MyDay.ReadyEdition, App.Translations.MyDay.ActPickEdition);

        return null;
    }

    private static bool NeedsEdition(AppDatabase db, Row activity, DefaultActivity template, Lookups lookups)
    {
        if (!activity.ProductId.HasValue || template == null) return false;

        var key = template.Id.ToString() + "|" + activity.ProductId.Value.ToString();
        bool cached;
        if (lookups.EditionCache.TryGetValue(key, out cached)) return cached;

        var current = ProductById(db, activity.DealProductId, lookups) ?? template.Product ?? ProductById(db, activity.SourceProductId, lookups);
        var value = false;
        if (current != null)
        {
            var nextRule = template.ActivityRules?.FirstOrDefault(r => r.ActivityState == ActivityState.NEXT);
            value = ProductFamilyUtils.NextProducts(nextRule).Any(p => ProductFamilyUtils.IsStrictDescendant(current, p));
        }

        lookups.EditionCache[key] = value;
        return value;
    }

    private static Product ProductById(AppDatabase db, Guid? id, Lookups lookups)
    {
        if (!id.HasValue) return null;
        Product product;
        if (!lookups.Products.TryGetValue(id.Value, out product))
        {
            product = db.ProductSet.FirstOrDefault(p => p.Id == id.Value);
            lookups.Products[id.Value] = product;
        }
        return product;
    }

    private static void Sort(QueueModel model)
    {
        model.Items = model.Items
          .OrderBy(i => (int)i.Section)

          .ThenBy(i => NewestFirst(i.Section) ? 0L : (i.PlannedTo?.Date ?? DateTime.MaxValue).Ticks)
          .ThenBy(i => NewestFirst(i.Section) || !i.Important ? 1 : 0)

          .ThenBy(i => NewestFirst(i.Section)
            ? -(i.PlannedTo ?? DateTime.MinValue).Ticks
            : (i.PlannedTo ?? DateTime.MaxValue).Ticks)
          .ThenBy(i => i.Title)
          .ToList();
    }

    private static bool NewestFirst(Section section)
      => section == Section.OverdueThisWeek || section == Section.OverdueBacklog;

    private static void ComputeAchievements(AppDatabase db, IBusinessContext ctx, QueueModel model, DateTime today)
    {

        var doneToday = VisibilityScope.MyActivities(db, ctx)
          .Where(a => (a.ActivityState != ActivityState.NEW && a.ActivityState != ActivityState.AI && a.ChangedAt.HasValue && a.ChangedAt.Value.Date == today)
                   || (a.EmailSentAt.HasValue && a.EmailSentAt.Value.Date == today))
          .Select(a => new
          {
              IsOpen = a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI,
              a.ChangedAt,
              a.EmailSentAt,
              TypeId = a.Type.Id,
          })
          .ToArray();

        var closed = doneToday
          .Where(a => !a.IsOpen && a.ChangedAt.HasValue && a.ChangedAt.Value.Date == today)
          .ToArray();

        model.StepsClosed = closed.Length;
        model.DoneToday = closed.Length;
        model.ConversationsDone = closed.Count(a => IsConversation(TypeById(a.TypeId)));
        model.EmailsSent = doneToday.Count(a => a.EmailSentAt.HasValue && a.EmailSentAt.Value.Date == today);

        var since = today.AddDays(-StreakWindowDays);
        var stamps = VisibilityScope.MyActivities(db, ctx)
          .Where(a => a.ActivityState != ActivityState.NEW && a.ActivityState != ActivityState.AI && a.ChangedAt.HasValue && a.ChangedAt.Value >= since)
          .Select(a => a.ChangedAt.Value)
          .ToArray();

        var activeDays = new HashSet<DateTime>(stamps.Select(s => s.Date));

        model.StreakDays = activeDays.Contains(today)
          ? StreakEndingAt(activeDays, today)
          : StreakEndingAt(activeDays, PreviousWorkingDay(today));

        model.BestStreakDays = activeDays
          .Where(d => !IsWeekend(d))
          .Select(d => StreakEndingAt(activeDays, d))
          .DefaultIfEmpty(0)
          .Max();
    }

    private static bool IsConversation(ActivityType type)
        => type == ActivityType.PhoneCall || type == ActivityType.Meeting;

    private static int StreakEndingAt(HashSet<DateTime> activeDays, DateTime end)
    {
        var streak = 0;
        var cursor = end;

        for (var guard = 0; guard <= StreakWindowDays + 2; guard++)
        {
            if (IsWeekend(cursor)) { cursor = cursor.AddDays(-1); continue; }
            if (!activeDays.Contains(cursor)) break;

            streak++;
            cursor = cursor.AddDays(-1);
        }

        return streak;
    }

    private static DateTime PreviousWorkingDay(DateTime day)
    {
        var cursor = day.AddDays(-1);
        while (IsWeekend(cursor)) cursor = cursor.AddDays(-1);
        return cursor;
    }

    private static bool IsWeekend(DateTime day)
      => day.DayOfWeek == DayOfWeek.Saturday || day.DayOfWeek == DayOfWeek.Sunday;

    private static string DescribeKind(ActivityType type)
    {
        if (type == null) return "Activity";
        if (type == ActivityType.PhoneCall) return "Call";
        if (type == ActivityType.Meeting) return "Meeting";
        if (type == ActivityType.OutgoingEmail) return "Email";
        if (type == ActivityType.IncomingEmail) return "Email in";
        if (type == ActivityType.Document) return "Document";
        return type.Name ?? "Activity";
    }

    private static string DescribeContext(Row activity)
    {
        var deal = activity.DealName;
        if (!string.IsNullOrWhiteSpace(deal)) return deal;

        var contact = !activity.HasContact ? null : (activity.ContactName + " " + activity.ContactSurname).Trim();
        return contact ?? "";
    }

    private static string SafeText(string value) => value ?? "";
}
