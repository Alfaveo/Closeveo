namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;

internal static class AssistantActions
{
    internal sealed class ActionContext
    {
        public AppDatabase Db;
        public Deal Deal;

        public AppUser Actor;

        public Activity Source;
        public IReadOnlyList<ProductKnowledge.CatalogEntry> Catalog;

        public bool ProposeOnly;

        public IReadOnlyList<Product> Products;

        public bool AllowNewDeal;

        public bool Confirmed;

        public bool Automatic;

        internal readonly Dictionary<Guid, IReadOnlyList<ProductKnowledge.CatalogEntry>> CatalogByProduct =
            new Dictionary<Guid, IReadOnlyList<ProductKnowledge.CatalogEntry>>();
    }

    internal sealed class ActionOutcome
    {
        public ActionRequest Request;
        public Activity Created;
        public Activity Existing;
        public Deal CreatedDeal;
        public Deal ExistingDeal;
        public Product DealProduct;
        public GeneratedDocument CreatedDocument;
        public GeneratedDocument ExistingDocument;
        public bool Proposed;
        public bool Pending;
        public string Description;
        public string Refusal;
        public List<string> Notes = new List<string>();
        public bool IsDocument;

        public bool Done => Created != null || CreatedDeal != null || CreatedDocument != null;

        public bool AlreadyThere => Existing != null || ExistingDeal != null || ExistingDocument != null;
    }

    internal static List<ActionOutcome> Execute(ActionContext ctx, IReadOnlyList<ActionRequest> actions)
    {
        var outcomes = new List<ActionOutcome>();
        if (ctx?.Db == null || actions == null)
            return outcomes;

        foreach (var request in actions)
            ExecuteOne(ctx, request, outcomes);

        return outcomes;
    }

    internal static ActionOutcome ExecuteOne(ActionContext ctx, ActionRequest request, List<ActionOutcome> earlier)
    {
        var outcome = new ActionOutcome { Request = request };
        earlier.Add(outcome);
        try
        {
            if (ctx.Deal == null)
                outcome.Refusal = App.Translations.Actions.NoDeal;
            else switch (request.Type)
                {
                    case AssistantProtocol.CreateActivity: CreateFromTemplate(ctx, request, outcome, earlier); break;
                    case AssistantProtocol.CreateMeeting: CreateDirectMeetingOrCall(ctx, request, outcome, earlier, ActivityType.Meeting, "meeting", defaultDuration: 30); break;
                    case AssistantProtocol.CreateCall: CreateDirectMeetingOrCall(ctx, request, outcome, earlier, ActivityType.PhoneCall, "call", defaultDuration: 15); break;
                    case AssistantProtocol.CreateTask: CreateTask(ctx, request, outcome, earlier); break;
                    case AssistantProtocol.CreateNote: CreateNote(ctx, request, outcome); break;
                    case AssistantProtocol.Reschedule: RescheduleActivity(ctx, request, outcome); break;
                    case AssistantProtocol.CreateDeal: CreateDeal(ctx, request, outcome); break;
                    default: outcome.Refusal = Texts.Format(App.Translations.Actions.UnknownType, request.Type); break;
                }
        }
        catch (Exception ex)
        {
            App.Log.Error($"AssistantActions: action {request} on deal '{ctx.Deal?.Name}' failed", ex);
            outcome.Refusal = Texts.Format(App.Translations.Actions.Failed, ex.Message);
            outcome.Created = null;
            outcome.CreatedDeal = null;
            outcome.CreatedDocument = null;
        }

        return outcome;
    }

    internal static ActionOutcome Placeholder(ActionRequest request, Activity created, Deal createdDeal,
        Activity existing, Deal existingDeal, bool proposed, string refusal, bool isDocument, Product dealProduct,
        GeneratedDocument createdDocument = null, GeneratedDocument existingDocument = null)
    {
        return new ActionOutcome
        {
            Request = request,
            Created = created,
            CreatedDeal = createdDeal,
            Existing = existing,
            ExistingDeal = existingDeal,
            CreatedDocument = createdDocument,
            ExistingDocument = existingDocument,
            Proposed = proposed,
            Refusal = refusal,
            IsDocument = isDocument,
            DealProduct = dealProduct,
        };
    }

    internal static GeneratedDocument DocumentOf(ActionContext ctx, ActionRequest request, List<ActionOutcome> earlier)
    {
        if (ctx?.Db == null || ctx.Deal == null || request == null || request.Type != AssistantProtocol.CreateActivity)
            return null;

        var probe = new List<ActionOutcome>(earlier ?? new List<ActionOutcome>()) { new ActionOutcome { Request = request } };
        if (!ResolveDeal(ctx, request.Deal, probe, out var deal, out var dealProduct, out _, out _) || deal == null)
            return null;
        var template = ProductKnowledge.Resolve(CatalogFor(ctx, deal, dealProduct), request.Template)?.Document;
        if (template == null)
            return null;

        Activity source = null;
        GeneratedDocument sourceDocument = null;
        if (!string.IsNullOrWhiteSpace(request.After))
        {
            if (!ResolveAfter(ctx, deal, request.After, probe, out source, out sourceDocument, out var proposed, out _) || proposed != null)
                return null;
        }
        else if (IsContextDeal(ctx, deal))
        {
            source = ctx.Source;
        }
        return FindExistingDocument(ctx.Db, deal, sourceDocument != null ? null : source, sourceDocument, template, decided: true);
    }

    private static bool ResolveDeal(ActionContext ctx, string raw, List<ActionOutcome> earlier,
        out Deal target, out Product proposedProduct, out string proposedLabel, out string why)
    {
        target = ctx.Deal;
        proposedProduct = null;
        proposedLabel = null;
        why = null;
        if (string.IsNullOrWhiteSpace(raw))
            return true;

        var key = raw.Trim();
        if (key.StartsWith("$"))
        {
            if (!int.TryParse(key.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                || n < 1 || n > earlier.Count - 1)
            {
                why = Texts.Format(App.Translations.Actions.DealRefNotEarlier, key);
                return false;
            }
            var source = earlier[n - 1];
            if (source.CreatedDeal != null) { target = source.CreatedDeal; return true; }
            if (source.ExistingDeal != null) { target = source.ExistingDeal; return true; }
            if (source.Proposed && source.DealProduct != null)
            {
                target = null;
                proposedProduct = source.DealProduct;
                proposedLabel = Texts.Format(App.Translations.Actions.ActionN, n);
                return true;
            }
            why = source.Request?.Type == AssistantProtocol.CreateDeal
                ? Texts.Format(App.Translations.Actions.DealNotCreated, n, string.IsNullOrWhiteSpace(source.Refusal) ? "" : ": " + source.Refusal)
                : Texts.Format(App.Translations.Actions.NotADealAction, n);
            return false;
        }

        if (!Guid.TryParse(key, out var id))
        {
            why = Texts.Format(App.Translations.Actions.DealRefInvalid, key);
            return false;
        }
        if (id == ctx.Deal.Id)
            return true;

        target = DealUtils.OpenDealsOfCustomer(ctx.Db, ctx.Deal).FirstOrDefault(d => d.Id == id);
        if (target == null)
        {
            why = Texts.Format(App.Translations.Actions.DealNotOfCustomer, key);
            return false;
        }
        return true;
    }

    private static IReadOnlyList<ProductKnowledge.CatalogEntry> CatalogFor(ActionContext ctx, Deal deal, Product product)
    {
        if (deal != null && IsContextDeal(ctx, deal))
            return ctx.Catalog;
        var p = deal != null ? deal.Product : product;
        if (p == null)
            return ctx.Catalog;
        if (!ctx.CatalogByProduct.TryGetValue(p.Id, out var catalog))
        {
            catalog = ProductKnowledge.Catalog(ctx.Db, p, deal?.Tenant ?? ctx.Deal?.Tenant);
            ctx.CatalogByProduct[p.Id] = catalog;
        }
        return catalog;
    }

    private static bool IsContextDeal(ActionContext ctx, Deal deal) =>
        deal != null && ctx.Deal != null && deal.Id == ctx.Deal.Id;

    private static string OnDeal(ActionContext ctx, Deal target, string proposedLabel) =>
        proposedLabel != null ? " " + Texts.Format(App.Translations.Actions.OnNewDealOf, proposedLabel)
        : target != null && !IsContextDeal(ctx, target) ? " " + Texts.Format(App.Translations.Actions.OnDeal, target.Name)
        : "";

    private static void CreateFromTemplate(ActionContext ctx, ActionRequest request, ActionOutcome outcome,
        List<ActionOutcome> earlier)
    {
        var db = ctx.Db;

        if (!ResolveDeal(ctx, request.Deal, earlier, out var deal, out var dealProduct, out var dealProposed, out var dealWhy))
        {
            outcome.Refusal = dealWhy;
            return;
        }
        if (dealProposed != null && !ctx.ProposeOnly)
        {
            outcome.Pending = true;
            outcome.Refusal = Texts.Format(App.Translations.Actions.DealNotConfirmed, dealProposed);
            return;
        }
        var onContextDeal = deal != null && IsContextDeal(ctx, deal);

        var customerDeal = deal ?? ctx.Deal;

        var entry = ProductKnowledge.Resolve(CatalogFor(ctx, deal, dealProduct), request.Template);
        if (entry == null)
        {
            outcome.Refusal = Texts.Format(App.Translations.Actions.TemplateUnavailable, request.Template);
            return;
        }
        outcome.IsDocument = entry.Document != null;
        if (entry.Document != null)
        {
            CreateDocument(ctx, request, outcome, earlier, entry.Document, deal, dealProposed);
            return;
        }
        var template = entry.Template;

        Activity after = null;
        GeneratedDocument afterDocument = null;
        string afterProposed = null;
        if (!string.IsNullOrWhiteSpace(request.After))
        {
            if (!ResolveAfter(ctx, deal, request.After, earlier, out after, out afterDocument, out afterProposed, out var why))
            {
                outcome.Refusal = why;
                return;
            }
        }
        else if (onContextDeal)
        {
            after = ctx.Source;
        }

        if (entry.Kind == "email" && ProductKnowledge.CarriesDocumentLink(template))
        {
            var followsDocument = afterDocument != null || afterProposed != null;
            if (!followsDocument)
            {
                var batchDocument = earlier.LastOrDefault(o => o != outcome && o.IsDocument
                    && (o.Done || o.AlreadyThere || o.Proposed));
                var document = batchDocument == null || batchDocument.Proposed ? null : DocumentOfOutcome(db, batchDocument);
                if (document != null)
                {
                    afterDocument = document;
                    after = null;
                }
                else if (batchDocument?.Proposed == true)
                    afterProposed = Texts.Format(App.Translations.Actions.ActionN, batchDocument.Request.Index);
                else
                {
                    outcome.Refusal = Texts.Format(App.Translations.Actions.NoDocumentBefore, template.Name);
                    return;
                }
            }
        }

        if (afterDocument != null && (deal == null || afterDocument.Deal == null || afterDocument.Deal.Id != deal.Id))
        {
            outcome.Refusal = Texts.Format(App.Translations.Actions.AfterNotOnDeal, request.After ?? DocumentLabel(afterDocument));
            return;
        }

        if (afterProposed != null && !ctx.ProposeOnly && !ctx.Automatic)
        {
            outcome.Pending = true;
            outcome.Refusal = Texts.Format(App.Translations.Actions.FollowsUnconfirmed, afterProposed);
            return;
        }

        var existing = afterProposed != null || deal == null ? null : FindExisting(db, deal, after, afterDocument, template, request);
        if (existing != null)
        {
            outcome.Existing = existing;
            outcome.Refusal = Texts.Format(App.Translations.Actions.AlreadyExists, existing.Name, existing?.ActivityState?.Name ?? existing?.ActivityState?.Code);
            return;
        }

        var name = ActivityUtils.ComposeActivityName(
            string.IsNullOrWhiteSpace(request.Name) ? template.Name : request.Name.Trim(),
            customerDeal, customerDeal.Contact);

        var assignee = ctx.Actor ?? customerDeal.Owner;
        var planned = PlannedFor(ctx, template.Type, request, template.DaysOffset, assignee, outcome);

        outcome.Description = $"{KindLabel(entry.Kind)} '{name}'"
            + (afterDocument != null ? " " + Texts.Format(App.Translations.Actions.After, DocumentLabel(afterDocument))
                : after != null ? " " + Texts.Format(App.Translations.Actions.After, after.Name)
                : afterProposed != null ? " " + Texts.Format(App.Translations.Actions.AfterProposed, afterProposed) : "")
            + OnDeal(ctx, deal, dealProposed)
            + (planned.HasValue
                ? Texts.Format(App.Translations.Actions.PlannedAt, planned.Value.ToString("d. M. yyyy HH:mm", CultureInfo.InvariantCulture))
                : App.Translations.Actions.NoDate);

        if (ctx.ProposeOnly || afterProposed != null)
        {
            outcome.Proposed = true;
            return;
        }

        Activity created;
        if (afterDocument != null)
        {

            created = ActivityChain.AddDocumentFollowUp(db, afterDocument, template);
            created.Name = name;
            created.AssignedTo = template.DefaultAssignmentTo ?? assignee ?? created.AssignedTo;
        }
        else if (after != null)
        {
            created = ActivityChain.AddFollowUpActivity(db, after, template, deal, name);
            created.AssignedTo = template.DefaultAssignmentTo ?? assignee ?? created.AssignedTo;
        }
        else
        {
            var born = new Activity
            {
                Name = name,
                AssignedTo = template.DefaultAssignmentTo ?? assignee,
                Description = template.Description ?? "",
                Deal = deal,
                Contact = deal.Contact,
                Type = template.Type,
                DefaultActivity = template,
                StepVisibility = template.StepVisibility,
            };

            AiOwnership.ApplyBirthState(db, born, template);
            created = db.ActivitySet.Add(born);
            ProductFamilyUtils.SeedFromDeal(db, created);
        }

        created.DealStage = deal.DealStage;
        created.PlannedTo = planned;
        ApplyNote(created, entry.Kind, request.Note, outcome);
        StampCreator(created, ctx.Actor);

        db.SaveChanges();

        if (created.Type == ActivityType.Meeting)
            PrepareInvitation(ctx, created);

        outcome.Created = created;
    }

    private static void CreateDocument(ActionContext ctx, ActionRequest request, ActionOutcome outcome,
        List<ActionOutcome> earlier, DocumentTemplate template, Deal deal, string dealProposed)
    {
        var db = ctx.Db;

        if (deal == null && dealProposed == null)
        {
            outcome.Refusal = App.Translations.Actions.NoDeal;
            return;
        }

        Activity source = null;
        GeneratedDocument sourceDocument = null;
        string afterProposed = null;
        if (!string.IsNullOrWhiteSpace(request.After))
        {
            if (!ResolveAfter(ctx, deal, request.After, earlier, out source, out sourceDocument, out afterProposed, out var why))
            {
                outcome.Refusal = why;
                return;
            }
            if (sourceDocument != null)
                source = sourceDocument.SourceActivity;
        }
        else if (deal != null && IsContextDeal(ctx, deal))
        {
            source = ctx.Source;
        }

        if (afterProposed != null && !ctx.ProposeOnly && !ctx.Automatic)
        {
            outcome.Pending = true;
            outcome.Refusal = Texts.Format(App.Translations.Actions.FollowsUnconfirmed, afterProposed);
            return;
        }

        var existing = afterProposed != null || deal == null
            ? null
            : FindExistingDocument(db, deal, sourceDocument != null ? null : source, sourceDocument, template);
        if (existing != null)
        {
            outcome.ExistingDocument = existing;
            outcome.Refusal = Texts.Format(App.Translations.Actions.AlreadyExists, DocumentLabel(existing),
                existing?.DocumentStatus?.Name ?? existing?.DocumentStatus?.Code);
            return;
        }

        string Sentence(string what) => $"{KindLabel("document")} '{what}'"
            + (sourceDocument != null ? " " + Texts.Format(App.Translations.Actions.After, DocumentLabel(sourceDocument))
                : source != null ? " " + Texts.Format(App.Translations.Actions.After, source.Name)
                : afterProposed != null ? " " + Texts.Format(App.Translations.Actions.AfterProposed, afterProposed) : "")
            + OnDeal(ctx, deal, dealProposed)
            + App.Translations.Actions.DocumentAsDraft;
        outcome.Description = Sentence(template.Name);

        if (ctx.ProposeOnly || ctx.Automatic || afterProposed != null)
        {
            outcome.Proposed = true;
            return;
        }
        if (deal == null)
        {

            outcome.Refusal = App.Translations.Actions.NoDeal;
            return;
        }

        var settings = DocumentFill.SettingsOf(db, template);
        var brief = "";
        if (!string.IsNullOrWhiteSpace(request.Note))
        {
            if (settings.RunsModel)
                brief = "<p>" + WebUtility.HtmlEncode(request.Note.Trim()) + "</p>";
            else
                outcome.Notes.Add(App.Translations.Actions.NoteNotUsed);
        }

        var document = DocumentFill.Create(db, new DocumentFill.Request
        {
            Template = template,
            Deal = deal,

            Owner = settings.Owner ?? ctx.Actor,
            Brief = brief,
            SourceActivity = source,
            SourceDocument = sourceDocument,
        });

        outcome.CreatedDocument = document;
        outcome.Description = Sentence(DocumentLabel(document));
    }

    internal static GeneratedDocument FindExistingDocument(AppDatabase db, Deal deal, Activity source,
        GeneratedDocument sourceDocument, DocumentTemplate template, bool decided = false)
    {
        if (db == null || deal == null || template == null)
            return null;

        var candidates = db.GeneratedDocumentSet.Where(d => d.Deal == deal && d.DocumentTemplate == template).ToList();
        return PickExistingDocument(candidates, source?.Id, sourceDocument?.Id, decided);
    }

    internal static GeneratedDocument PickExistingDocument(IEnumerable<GeneratedDocument> candidates, Guid? source,
        Guid? sourceDocument, bool decided = false)
    {
        var live = (candidates ?? Enumerable.Empty<GeneratedDocument>())
            .Where(d => d != null && d.DocumentStatus != DocumentStatus.CANCELED)
            .OrderByDescending(d => d.DateCreated)
            .ToList();
        if (sourceDocument.HasValue)
            return live.FirstOrDefault(d => d.SourceDocument != null && d.SourceDocument.Id == sourceDocument.Value);
        if (source.HasValue)

            return live.FirstOrDefault(d => (d.SourceActivity != null && d.SourceActivity.Id == source.Value)
                || (d.SourceActivity == null && d.Activity?.PreviousActivity != null && d.Activity.PreviousActivity.Id == source.Value));
        return live.FirstOrDefault(d => decided || d.DocumentStatus == null || d.DocumentStatus == DocumentStatus.NEW);
    }

    private static GeneratedDocument DocumentOfOutcome(AppDatabase db, ActionOutcome o)
    {
        if (o == null)
            return null;
        return o.CreatedDocument ?? o.ExistingDocument ?? DocumentOfStep(db, o.Created ?? o.Existing);
    }

    private static GeneratedDocument DocumentOfStep(AppDatabase db, Activity step)
    {
        if (step == null || step.Type != ActivityType.Document)
            return null;
        var document = StepRunner.FindExistingDocument(db, step);
        return document == null || document.DocumentStatus == DocumentStatus.CANCELED ? null : document;
    }

    internal static string DocumentLabel(GeneratedDocument document)
    {
        if (document == null)
            return "";
        var number = (document.DocumentNumber ?? "").Trim();
        var name = (document.DocumentTemplate?.Name ?? document.Name ?? "").Trim();
        if (number.Length == 0 || name.Contains(number))
            return name;
        return name.Length == 0 ? number : number + " " + name;
    }

    private static bool ResolveAfter(ActionContext ctx, Deal deal, string raw, List<ActionOutcome> earlier,
        out Activity after, out GeneratedDocument afterDocument, out string afterProposed, out string why)
    {
        after = null;
        afterDocument = null;
        afterProposed = null;
        why = null;
        var key = raw.Trim();

        if (key.StartsWith("$"))
        {
            if (!int.TryParse(key.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                || n < 1 || n > earlier.Count - 1)
            {
                why = Texts.Format(App.Translations.Actions.AfterRefNotEarlier, key);
                return false;
            }
            var target = earlier[n - 1];
            if (target.Proposed) { afterProposed = Texts.Format(App.Translations.Actions.ActionN, n); return true; }
            afterDocument = DocumentOfOutcome(ctx.Db, target);
            if (afterDocument != null) return true;
            if (target.Created != null) { after = target.Created; return true; }

            if (target.Existing != null) { after = target.Existing; return true; }
            why = Texts.Format(App.Translations.Actions.FollowsNotDone, n);
            return false;
        }

        if (!Guid.TryParse(key, out var id))
        {
            why = Texts.Format(App.Translations.Actions.AfterRefInvalid, key);
            return false;
        }

        if (deal == null)
        {
            why = Texts.Format(App.Translations.Actions.AfterOnProposedDeal, key);
            return false;
        }
        after = ctx.Db.ActivitySet.FirstOrDefault(a => a.Id == id && a.Deal == deal);
        if (after == null)
        {

            var document = ctx.Db.GeneratedDocumentSet.FirstOrDefault(d => d.Id == id && d.Deal == deal);
            if (document != null && document.DocumentStatus != DocumentStatus.CANCELED)
            {
                afterDocument = document;
                return true;
            }
        }
        if (after == null || ActivityUtils.IsCancelled(after))
        {
            after = null;
            why = Texts.Format(App.Translations.Actions.AfterNotOnDeal, key);
            return false;
        }
        afterDocument = DocumentOfStep(ctx.Db, after);
        if (afterDocument != null)
            after = null;
        return true;
    }

    private static Activity FindExisting(AppDatabase db, Deal deal, Activity after, GeneratedDocument afterDocument,
        DefaultActivity template, ActionRequest request)
    {
        if (afterDocument != null)
        {
            return db.ActivitySet.FirstOrDefault(a => a.GeneratedDocument == afterDocument
                && a.DefaultActivity == template
                && a.ActivityState != ActivityState.CANCEL);
        }

        if (after != null)
        {
            return db.ActivitySet.FirstOrDefault(a => a.PreviousActivity == after
                && a.DefaultActivity == template
                && a.ActivityState != ActivityState.CANCEL);
        }

        if (!string.IsNullOrWhiteSpace(request.Name) && request.Planned.HasValue)
            return null;

        return db.ActivitySet.FirstOrDefault(a => a.Deal == deal
            && a.DefaultActivity == template
            && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI));
    }

    private static DateTime? PlannedFor(ActionContext ctx, ActivityType type, ActionRequest request, long daysOffset,
        AppUser assignee, ActionOutcome outcome)
    {
        DateTime? planned = request.Planned;
        if (planned.HasValue && planned.Value < DateTime.Now.AddMinutes(-5))
        {
            outcome.Notes.Add(Texts.Format(App.Translations.Actions.DateInPast, request.PlannedRaw));
            planned = null;
        }

        if (!planned.HasValue)
            planned = CallPlanner.PlanFor(assignee, DateTime.Now.AddDays(daysOffset));

        var dated = type == ActivityType.PhoneCall || type == ActivityType.Meeting;

        if (dated && ctx.Confirmed)
        {
            if (CalendarWouldPush(assignee) && !(ctx.Automatic && type == ActivityType.PhoneCall))
                outcome.Notes.Add(ctx.Automatic ? App.Translations.Actions.InvitationWaits : App.Translations.Actions.ConfirmSendsInvitation);
            return planned;
        }
        if (dated && CalendarWouldPush(assignee))
        {
            if (request.Planned.HasValue)
                outcome.Notes.Add(Texts.Format(App.Translations.Actions.SetDateByHand, request.PlannedRaw));
            return null;
        }

        return planned;
    }

    internal static bool CalendarWouldPush(AppUser assignee)
    {
        try
        {
            return TenantConfig.MicrosoftOf(assignee?.HomeTenant?.Id ?? TenantConfig.AmbientTenantId()).CalendarAutoPush && CalendarSync.IsCalendarUser(assignee);
        }
        catch (Exception)
        {

            return false;
        }
    }

    private static void ApplyNote(Activity created, string kind, string note, ActionOutcome outcome)
    {
        if (string.IsNullOrWhiteSpace(note))
            return;

        var html = "<p>" + WebUtility.HtmlEncode(note.Trim()) + "</p>";
        switch (kind)
        {
            case "task":
            case "note":
                created.Description = (created.Description ?? "") + html;
                break;
            default:

                outcome.Notes.Add(Texts.Format(App.Translations.Actions.NoteKept, note.Trim()));
                break;
        }
    }

    private static void CreateDirectMeetingOrCall(ActionContext ctx, ActionRequest request, ActionOutcome outcome,
        List<ActionOutcome> earlier, ActivityType activityType, string kind, int defaultDuration)
    {
        var db = ctx.Db;

        if (!ResolveDeal(ctx, request.Deal, earlier, out var deal, out _, out var dealProposed, out var dealWhy))
        {
            outcome.Refusal = dealWhy;
            return;
        }
        if (dealProposed != null && !ctx.ProposeOnly)
        {
            outcome.Pending = true;
            outcome.Refusal = Texts.Format(App.Translations.Actions.DealNotConfirmed, dealProposed);
            return;
        }
        var customerDeal = deal ?? ctx.Deal;

        var assignee = ctx.Actor ?? customerDeal.Owner;
        if (!string.IsNullOrWhiteSpace(request.Assignee))
        {
            assignee = ResolveUser(db, request.Assignee, out var why);
            if (assignee == null)
            {
                outcome.Refusal = why;
                return;
            }
        }

        var rawName = string.IsNullOrWhiteSpace(request.Name)
            ? (activityType == ActivityType.Meeting ? KindLabel("meeting") : KindLabel("call"))
            : request.Name.Trim();
        var name = ActivityUtils.ComposeActivityName(rawName, customerDeal, customerDeal.Contact);
        var planned = PlannedFor(ctx, activityType, request, daysOffset: 1, assignee, outcome);
        var duration = request.Duration ?? defaultDuration;

        if (deal != null)
        {
            var openSameType = db.ActivitySet
                .Where(a => a.Deal == deal && a.Type == activityType && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI))
                .ToList();
            var duplicate = openSameType.FirstOrDefault(a =>
                string.Equals((a.Name ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase)
                || (planned.HasValue && a.PlannedTo.HasValue && Math.Abs((a.PlannedTo.Value - planned.Value).TotalMinutes) <= 30));
            if (duplicate != null)
            {
                outcome.Existing = duplicate;
                outcome.Refusal = Texts.Format(App.Translations.Actions.AlreadyExists, duplicate.Name, duplicate?.ActivityState?.Name ?? duplicate?.ActivityState?.Code);
                return;
            }
        }

        outcome.Description = $"{KindLabel(kind)} '{name}'"
            + OnDeal(ctx, deal, dealProposed)
            + (planned.HasValue
                ? Texts.Format(App.Translations.Actions.PlannedAt, planned.Value.ToString("d. M. yyyy HH:mm", CultureInfo.InvariantCulture))
                : App.Translations.Actions.NoDate);

        if (ctx.ProposeOnly)
        {
            outcome.Proposed = true;
            return;
        }

        var noteText = !string.IsNullOrWhiteSpace(request.Note) ? request.Note.Trim() : (request.Text ?? "").Trim();
        var created = db.ActivitySet.Add(new Activity
        {
            Name = name,
            Description = string.IsNullOrWhiteSpace(noteText) ? "" : "<p>" + WebUtility.HtmlEncode(noteText).Replace("\n", "<br>") + "</p>",
            Type = activityType,
            ActivityState = ActivityState.NEW,
            StepVisibility = StepVisibility.BUSINESS,
            AssignedTo = assignee,
            PlannedTo = planned,
            PlannedEnd = planned.HasValue ? planned.Value.AddMinutes(duration) : (DateTime?)null,
            Duration = duration,
            Deal = deal,
            Contact = deal.Contact,
            PreviousActivity = IsContextDeal(ctx, deal) ? ctx.Source : null,
            DealStage = deal.DealStage,
        });
        ProductFamilyUtils.SeedFromDeal(db, created);
        StampCreator(created, ctx.Actor);

        if (activityType == ActivityType.Meeting && CalendarWouldPush(assignee))
            created.CalendarSubject = rawName;

        db.SaveChanges();

        if (created.Type == ActivityType.Meeting)
            PrepareInvitation(ctx, created);

        outcome.Created = created;
    }

    private static void PrepareInvitation(ActionContext ctx, Activity meeting)
    {
        SmartActivityEngine.EnsureMeetingInvitationDrafted(ctx.Db, meeting);
        if (!ctx.Automatic)
            ActivityIntake.QueueCalendarPush(ctx.Db, meeting, ActivityUtils.SafeAssignedTo(meeting));
    }

    private static void CreateTask(ActionContext ctx, ActionRequest request, ActionOutcome outcome, List<ActionOutcome> earlier)
    {
        var db = ctx.Db;

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            outcome.Refusal = App.Translations.Actions.TaskNeedsName;
            return;
        }

        if (!ResolveDeal(ctx, request.Deal, earlier, out var deal, out _, out var dealProposed, out var dealWhy))
        {
            outcome.Refusal = dealWhy;
            return;
        }
        if (dealProposed != null && !ctx.ProposeOnly)
        {
            outcome.Pending = true;
            outcome.Refusal = Texts.Format(App.Translations.Actions.DealNotConfirmed, dealProposed);
            return;
        }
        var customerDeal = deal ?? ctx.Deal;

        var assignee = ctx.Actor ?? customerDeal.Owner;
        if (!string.IsNullOrWhiteSpace(request.Assignee))
        {
            assignee = ResolveUser(db, request.Assignee, out var why);
            if (assignee == null)
            {
                outcome.Refusal = why;
                return;
            }
        }

        DateTime planned = DateTime.Now;
        if (request.Planned.HasValue && request.Planned.Value >= DateTime.Now.AddMinutes(-5))
            planned = request.Planned.Value;
        else if (request.Planned.HasValue)
            outcome.Notes.Add(Texts.Format(App.Translations.Actions.DateInPast, request.PlannedRaw));

        var name = request.Name.Trim();
        var duplicate = deal == null ? null : db.ActivitySet.FirstOrDefault(a => a.Deal == deal && a.Type == ActivityType.Task
            && a.Name == name && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI));
        if (duplicate != null)
        {
            outcome.Existing = duplicate;
            outcome.Refusal = Texts.Format(App.Translations.Actions.TaskOpen, duplicate.Name);
            return;
        }

        outcome.Description = Texts.Format(App.Translations.Actions.TaskDescription, name, assignee?.Name ?? "-",
            OnDeal(ctx, deal, dealProposed), planned.ToString("d. M. yyyy", CultureInfo.InvariantCulture));
        if (ctx.ProposeOnly)
        {
            outcome.Proposed = true;
            return;
        }

        var task = db.ActivitySet.Add(new Activity
        {
            Name = name,
            Description = "<p>" + WebUtility.HtmlEncode((request.Text ?? "").Trim()) + "</p>",
            Type = ActivityType.Task,
            ActivityState = ActivityState.NEW,
            StepVisibility = StepVisibility.BUSINESS,
            AssignedTo = assignee,
            PlannedTo = planned,
            Deal = deal,
            Contact = deal.Contact,

            PreviousActivity = IsContextDeal(ctx, deal) ? ctx.Source : null,
            DealStage = deal.DealStage,
        });
        ProductFamilyUtils.SeedFromDeal(db, task);
        StampCreator(task, ctx.Actor);

        db.SaveChanges();
        outcome.Created = task;
    }

    private static void CreateNote(ActionContext ctx, ActionRequest request, ActionOutcome outcome)
    {
        var db = ctx.Db;
        var deal = ctx.Deal;
        var name = string.IsNullOrWhiteSpace(request.Name) ? App.Translations.Actions.KindNote : request.Name.Trim();
        if (string.IsNullOrWhiteSpace(request.Text))
        {
            outcome.Refusal = App.Translations.Actions.NoteNeedsText;
            return;
        }

        outcome.Description = Texts.Format(App.Translations.Actions.NoteDescription, name);
        if (ctx.ProposeOnly)
        {
            outcome.Proposed = true;
            return;
        }

        var note = db.ActivitySet.Add(new Activity
        {
            Name = name,
            Description = "<p>" + WebUtility.HtmlEncode(request.Text.Trim()).Replace("\n", "<br>") + "</p>",
            Type = ActivityType.Note,
            ActivityState = ActivityState.NEW,
            StepVisibility = StepVisibility.BUSINESS,
            Deal = deal,
            Contact = deal.Contact,
            AssignedTo = ctx.Actor ?? deal.Owner,
            PlannedTo = DateTime.Now,
            PreviousActivity = ctx.Source,
            DealStage = deal.DealStage,
        });
        StampCreator(note, ctx.Actor);
        db.SaveChangesWithoutEventPropagation();

        deal.Activities ??= new List<Activity>();
        if (!deal.Activities.Any(a => a == note))
            deal.Activities.Add(note);
        if (note.CanChangeState(ActivityState.CLOSE))
            note.ActivityState = ActivityState.CLOSE;
        db.SaveChangesWithoutEventPropagation();
        outcome.Created = note;
    }

    private static void RescheduleActivity(ActionContext ctx, ActionRequest request, ActionOutcome outcome)
    {
        var db = ctx.Db;
        var deal = ctx.Deal;

        if (!Guid.TryParse(request.Activity ?? "", out var id))
        {
            outcome.Refusal = Texts.Format(App.Translations.Actions.NotActivityId, request.Activity);
            return;
        }

        var activity = db.ActivitySet.FirstOrDefault(a => a.Id == id && a.Deal == deal);
        if (activity == null)
        {
            outcome.Refusal = Texts.Format(App.Translations.Actions.ActivityNotOnDeal, request.Activity);
            return;
        }
        if (!AiOwnership.IsOpen(activity.ActivityState))
        {
            outcome.Refusal = Texts.Format(App.Translations.Actions.OnlyOpenMoves, activity.Name,
                activity?.ActivityState?.Name ?? activity?.ActivityState?.Code);
            return;
        }
        if (!StepRunner.IsPlainActivity(activity?.DefaultActivity))
        {
            outcome.Refusal = Texts.Format(App.Translations.Actions.EngineStep, activity.Name);
            return;
        }

        var dated = activity.Type != ActivityType.Task && activity.Type != ActivityType.OutgoingEmail;
        if (dated && !ctx.Confirmed)
        {
            outcome.Refusal = Texts.Format(App.Translations.Actions.MoveByHand, activity.Name,
                activity?.Type?.Name ?? activity?.Type?.Code);
            return;
        }

        if (dated && !string.IsNullOrWhiteSpace(activity.MeetingCalendarId))
        {
            outcome.Existing = activity;
            outcome.Refusal = Texts.Format(App.Translations.Actions.CustomerBooked, activity.Name);
            return;
        }
        if (!request.Planned.HasValue || request.Planned.Value < DateTime.Now.AddMinutes(-5))
        {
            outcome.Refusal = Texts.Format(App.Translations.Actions.DateMissing, request.PlannedRaw);
            return;
        }

        var target = request.HasTime || !activity.PlannedTo.HasValue
            ? request.Planned.Value
            : request.Planned.Value.Date + activity.PlannedTo.Value.TimeOfDay;
        if (activity.PlannedTo.HasValue && SamePlan(activity.PlannedTo.Value, target, request.HasTime))
        {
            outcome.Existing = activity;
            outcome.Refusal = Texts.Format(App.Translations.Actions.AlreadyPlanned, activity.Name,
                activity.PlannedTo.Value.ToString("d. M. yyyy HH:mm", CultureInfo.InvariantCulture));
            return;
        }

        outcome.Description = Texts.Format(App.Translations.Actions.MovedTo, activity.Name, target.ToString("d. M. yyyy HH:mm", CultureInfo.InvariantCulture))
            + (activity.PlannedTo.HasValue
                ? " " + Texts.Format(App.Translations.Actions.WasPlanned, activity.PlannedTo.Value.ToString("d. M. yyyy HH:mm", CultureInfo.InvariantCulture))
                : "");
        if (dated && !string.IsNullOrWhiteSpace(activity.MeetingExternalEventId))
            outcome.Notes.Add(App.Translations.Actions.CalendarAlreadySent);

        if (ctx.ProposeOnly || (ctx.Automatic && activity.Type == ActivityType.Meeting
                && !string.IsNullOrWhiteSpace(activity.MeetingExternalEventId)))
        {
            outcome.Proposed = true;
            return;
        }

        NextMeetingDate.ShiftPlannedEnd(activity, activity.PlannedTo, target);
        activity.PlannedTo = target;
        db.SaveChanges();
        outcome.Created = activity;
    }

    internal static bool SamePlan(DateTime current, DateTime proposed, bool hasTime) =>
        hasTime ? Math.Abs((current - proposed).TotalMinutes) < 1 : current.Date == proposed.Date;

    private static void CreateDeal(ActionContext ctx, ActionRequest request, ActionOutcome outcome)
    {
        var db = ctx.Db;
        var source = ctx.Deal;

        if (!ctx.AllowNewDeal)
        {
            outcome.Refusal = App.Translations.Actions.NewDealOnlyFromCommitments;
            return;
        }

        var product = ProductKnowledge.ResolveProduct(ctx.Products, request.Product);
        if (product == null)
        {
            outcome.Refusal = Texts.Format(App.Translations.Actions.ProductNotListed, request.Product);
            return;
        }
        outcome.DealProduct = product;
        if (source.Product != null && source.Product.Id == product.Id)
        {
            outcome.Refusal = Texts.Format(App.Translations.Actions.SameProduct, product.Name);
            return;
        }
        if (ProductFamilyUtils.HasChildren(db, product))
        {
            outcome.Refusal = Texts.Format(App.Translations.Actions.FamilyRoot, product.Name);
            return;
        }

        var existing = DealUtils.FindLinkedDeal(db, source, product)
            ?? DealUtils.OpenDealsOfCustomer(db, source).FirstOrDefault(d => d.Product != null && d.Product.Id == product.Id);
        if (existing != null)
        {
            outcome.ExistingDeal = existing;
            outcome.Refusal = Texts.Format(App.Translations.Actions.CustomerHasDeal, existing.Name, product.Name);
            return;
        }

        DateTime? planned = null;
        if (request.Planned.HasValue && request.Planned.Value >= DateTime.Now.AddMinutes(-5))
            planned = request.Planned.Value;
        else if (request.Planned.HasValue)
            outcome.Notes.Add(Texts.Format(App.Translations.Actions.DateInPast, request.PlannedRaw));

        outcome.Description = Texts.Format(App.Translations.Actions.NewDealDescription, product.Name)
            + (string.IsNullOrWhiteSpace(request.Name) ? "" : $" ('{request.Name.Trim()}')")
            + (planned.HasValue
                ? Texts.Format(App.Translations.Actions.FirstMeetingAt, planned.Value.ToString("d. M. yyyy HH:mm", CultureInfo.InvariantCulture))
                : "");
        if (ctx.ProposeOnly)
        {
            outcome.Proposed = true;
            return;
        }

        Deal created;
        string notice;
        try
        {
            created = DealUtils.EnsureLinkedDeal(db, source, product, ctx.Actor, null, out notice);
        }

        catch (Exception ex) when (ex is BusinessException || ex is InvalidOperationException)
        {
            outcome.Refusal = ex.Message;
            return;
        }

        var changed = false;
        if (!string.IsNullOrWhiteSpace(request.Name))
        {
            created.Name = request.Name.Trim();
            changed = true;
        }
        if (!string.IsNullOrWhiteSpace(request.Note) && string.IsNullOrWhiteSpace(created.Description))
        {
            created.Description = "<p>" + WebUtility.HtmlEncode(request.Note.Trim()) + "</p>";
            changed = true;
        }
        if (changed)
            db.SaveChanges();

        if (planned.HasValue)
        {
            var first = db.ActivitySet

                .Where(a => a.Deal == created && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI)
                    && (a.Type == ActivityType.PhoneCall || a.Type == ActivityType.Meeting))
                .ToList()
                .OrderBy(a => a.PlannedTo ?? DateTime.MaxValue)
                .FirstOrDefault();
            if (first != null)
            {
                NextMeetingDate.ShiftPlannedEnd(first, first.PlannedTo, planned.Value);
                first.PlannedTo = planned.Value;
                db.SaveChanges();
                outcome.Notes.Add(Texts.Format(App.Translations.Actions.FirstPlanned, first.Name,
                    planned.Value.ToString("d. M. yyyy HH:mm", CultureInfo.InvariantCulture)));
            }
            else
            {
                outcome.Notes.Add(App.Translations.Actions.FunnelNoCall);
            }
        }

        if (!string.IsNullOrWhiteSpace(notice))
            outcome.Notes.Add(notice);
        outcome.CreatedDeal = created;
    }

    private static void StampCreator(Activity activity, AppUser actor)
    {
        var account = actor?.Account;
        if (account != null)
            activity.UserCreated = account;
        activity.Source = ActivitySource.Assistant;
    }

    internal static AppUser ResolveUser(AppDatabase db, string name, out string why)
    {
        why = null;
        var key = (name ?? "").Trim();
        var users = TenantMatch.Users(db).ToList();

        var exact = users.Where(u => string.Equals((u.Name ?? "").Trim(), key, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1)
            return exact[0];

        var prefix = users.Where(u => (u.Name ?? "").Trim().StartsWith(key, StringComparison.OrdinalIgnoreCase)).ToList();
        if (prefix.Count == 1)
            return prefix[0];

        why = Texts.Format(prefix.Count > 1 || exact.Count > 1 ? App.Translations.Actions.UserAmbiguous : App.Translations.Actions.UserUnknown,
            key, string.Join(", ", users.Select(u => u.Name).Where(n => !string.IsNullOrWhiteSpace(n))));
        return null;
    }

    private static string KindLabel(string kind) => kind switch
    {
        "document" => App.Translations.Actions.KindDocument,
        "email" => App.Translations.Actions.KindEmail,
        "call" => App.Translations.Actions.KindCall,
        "meeting" => App.Translations.Actions.KindMeeting,
        "task" => App.Translations.Actions.KindTask,
        "note" => App.Translations.Actions.KindNote,
        _ => App.Translations.Actions.KindActivity,
    };

    internal static string TypeLabel(string type) => type switch
    {
        AssistantProtocol.CreateActivity => App.Translations.Actions.KindActivity,
        AssistantProtocol.CreateMeeting => App.Translations.Actions.KindMeeting,
        AssistantProtocol.CreateCall => App.Translations.Actions.KindCall,
        AssistantProtocol.CreateTask => App.Translations.Actions.KindTask,
        AssistantProtocol.CreateNote => App.Translations.Actions.KindNote,
        AssistantProtocol.Reschedule => App.Translations.Actions.TypeReschedule,
        AssistantProtocol.CreateDeal => App.Translations.Actions.TypeNewDeal,
        _ => App.Translations.Actions.TypeOther,
    };

    internal static string Describe(IReadOnlyList<ActionOutcome> outcomes, Func<Activity, string> urlOf)
    {
        if (outcomes == null || outcomes.Count == 0)
            return "";

        var sb = new StringBuilder();
        var done = outcomes.Where(o => o.Created != null || o.CreatedDocument != null).ToList();
        var proposed = outcomes.Where(o => o.Proposed).ToList();
        var refused = outcomes.Where(o => o.Created == null && o.CreatedDocument == null && !o.Proposed).ToList();

        if (done.Count > 0)
        {
            sb.Append("**").Append(App.Translations.Actions.Created).Append(":**\n");
            foreach (var o in done)
            {
                if (o.CreatedDocument != null)
                    sb.Append("- [").Append(o.Description ?? DocumentLabel(o.CreatedDocument)).Append("](").Append(UrlOf(o.CreatedDocument)).Append(')')
                      .Append(" - ").Append(App.Translations.Actions.DocumentBeingGenerated);
                else
                    sb.Append("- [").Append(o.Description ?? o.Created.Name).Append("](").Append(urlOf(o.Created)).Append(')');
                foreach (var n in o.Notes)
                    sb.Append("; ").Append(n);
                sb.Append('\n');
            }
        }

        if (proposed.Count > 0)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append("**").Append(App.Translations.Actions.Proposed).Append(":**\n");
            foreach (var o in proposed)
            {
                sb.Append("- ").Append(o.Description);
                foreach (var n in o.Notes)
                    sb.Append("; ").Append(n);
                sb.Append('\n');
            }
        }

        if (refused.Count > 0)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append("**").Append(App.Translations.Actions.NotDone).Append(":**\n");
            foreach (var o in refused)
            {
                sb.Append("- ").Append(TypeLabel(o.Request?.Type)).Append(": ").Append(o.Refusal);
                if (o.Existing != null)
                    sb.Append(" [").Append(App.Translations.Actions.Open).Append("](").Append(urlOf(o.Existing)).Append(')');
                else if (o.ExistingDocument != null)
                    sb.Append(" [").Append(App.Translations.Actions.Open).Append("](").Append(UrlOf(o.ExistingDocument)).Append(')');
                sb.Append('\n');
            }
        }

        return sb.ToString().TrimEnd();
    }

    internal static string UrlOf(Activity activity)
    {
        try
        {
            return App.Urls.Pages.Activity_detail.Generate(activity.Id);
        }
        catch (Exception)
        {
            return "#" + activity?.Id;
        }
    }

    internal static string UrlOf(GeneratedDocument document)
    {
        try
        {
            return App.Urls.Pages.Document_detail.Generate(document);
        }
        catch (Exception)
        {
            return "#" + document?.Id;
        }
    }
}
