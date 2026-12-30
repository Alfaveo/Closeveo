namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

public static class ActivityProposals
{

    internal static List<ActivityProposal> RowsOf(AppDatabase db, Activity step)
    {
        if (db == null || step == null)
            return new List<ActivityProposal>();

        return db.ActivityProposalSet.Where(p => p.Step == step).ToList()
            .OrderBy(p => p.Index == 0 ? long.MaxValue : p.Index)
            .ThenBy(p => p.DateCreated)
            .ToList();
    }

    public static bool HasPending(AppDatabase db, Activity step) =>
        db != null && step != null && db.ActivityProposalSet.Any(p => p.Step == step && p.Status == ProposalStatus.PROPOSED);

    public static bool AllDecided(AppDatabase db, Activity step) => !HasPending(db, step);

    internal static AssistantActions.ActionContext ContextFor(AppDatabase db, Activity step, AppUser actor, bool proposeOnly)
    {
        var call = CallEvidenceRunner.IsCall(step) ? step : step?.PreviousActivity;
        var deal = step?.Deal ?? call?.Deal;
        if (call == null || deal == null)
            return null;

        var product = ProductFamilyUtils.SelectedProduct(call) ?? deal.Product;
        return new AssistantActions.ActionContext
        {
            Db = db,
            Deal = deal,
            Actor = actor ?? ActivityUtils.SafeAssignedTo(call),
            Source = call,
            Catalog = ProductKnowledge.Catalog(db, product, deal.Tenant),
            Products = ProductKnowledge.Products(db, deal.Tenant),
            ProposeOnly = proposeOnly,
            AllowNewDeal = true,
            Confirmed = true,
        };
    }

    internal static int Record(AppDatabase db, Activity step, IReadOnlyList<AssistantActions.ActionOutcome> outcomes)
    {
        var kept = new List<ActivityProposal>();
        foreach (var row in RowsOf(db, step))
        {
            if (row.Status == ProposalStatus.CONFIRMED || row.Status == ProposalStatus.DISMISSED)
                kept.Add(row);
            else
                db.ActivityProposalSet.Delete(row);
        }

        var claimed = new HashSet<Guid>();
        var pending = 0;

        var canonical = kept.Any(k => k.Kind == AssistantProtocol.CreateActivity) ? DocumentIds(db, step) : null;
        foreach (var outcome in outcomes ?? Array.Empty<AssistantActions.ActionOutcome>())
        {
            var draft = Draft(outcome);

            var callHost = CallEvidenceRunner.IsCall(step) ? step : step?.PreviousActivity;
            if (!string.IsNullOrEmpty(draft.Title) && callHost != null)
                draft.Title = draft.Title.Replace(" " + Texts.Format(App.Translations.Actions.After, callHost.Name), "");
            var repeat = kept.FirstOrDefault(k => !claimed.Contains(k.Id) && Repeats(k, draft, canonical));
            if (repeat != null)
            {
                claimed.Add(repeat.Id);
                repeat.Index = draft.Index;
                continue;
            }

            db.ActivityProposalSet.Add(new ActivityProposal
            {
                Step = step,
                Index = draft.Index,
                Kind = draft.Kind,
                Title = Clip(draft.Title, 400),
                Reason = draft.Reason ?? "",
                Message = Clip(draft.Message, 400),
                RawJson = draft.RawJson ?? "",
                Status = draft.Status,
                Activity = draft.Activity,
                Deal = draft.Deal,
            });
            if (draft.Status == ProposalStatus.PROPOSED)
                pending++;
        }

        foreach (var k in kept)
            if (!claimed.Contains(k.Id))
                k.Index = 0;

        db.SaveChangesWithoutEventPropagation();
        return pending;
    }

    private sealed class RowDraft
    {
        public long Index;
        public string Kind;
        public string Title;
        public string Reason;
        public string Message;
        public string RawJson;
        public ProposalStatus Status;
        public Activity Activity;
        public Deal Deal;
    }

    private static RowDraft Draft(AssistantActions.ActionOutcome o)
    {
        var request = o.Request ?? new ActionRequest();
        var notes = string.Join("; ", o.Notes ?? new List<string>());
        var draft = new RowDraft
        {
            Index = request.Index,
            Kind = request.Type ?? "",
            Reason = request.Reason,
            RawJson = request.RawJson,
            Title = o.Description,
            Message = notes,
        };

        if (o.Proposed)
        {
            draft.Status = ProposalStatus.PROPOSED;
            return draft;
        }
        if (o.Done)
        {

            draft.Status = ProposalStatus.CONFIRMED;
            draft.Activity = o.Created;
            draft.Deal = o.CreatedDeal;
            return draft;
        }

        var move = MoveOfExisting(o);
        if (move != null)
            return move;

        if (o.AlreadyThere)
        {

            draft.Status = ProposalStatus.EXISTS;
            draft.Activity = o.Existing;
            draft.Deal = o.ExistingDeal;
            draft.Title = (o.Refusal ?? o.Description ?? "").TrimEnd('.');
            return draft;
        }

        draft.Status = ProposalStatus.REFUSED;
        draft.Title = o.Description ?? Label(request);
        draft.Message = string.IsNullOrWhiteSpace(notes) ? o.Refusal : o.Refusal + "; " + notes;
        return draft;
    }

    private static RowDraft MoveOfExisting(AssistantActions.ActionOutcome o)
    {
        var request = o.Request;
        var existing = o.Existing;
        if (request == null || existing == null || !request.Planned.HasValue)
            return null;
        if (request.Type != AssistantProtocol.CreateActivity && request.Type != AssistantProtocol.CreateTask)
            return null;

        if (!AiOwnership.IsOpen(existing.ActivityState) || !StepRunner.IsPlainActivity(existing.DefaultActivity))
            return null;
        if (!string.IsNullOrWhiteSpace(existing.MeetingCalendarId) || request.Planned.Value < DateTime.Now.AddMinutes(-5))
            return null;

        var target = request.HasTime || !existing.PlannedTo.HasValue
            ? request.Planned.Value
            : request.Planned.Value.Date + existing.PlannedTo.Value.TimeOfDay;
        if (existing.PlannedTo.HasValue && AssistantActions.SamePlan(existing.PlannedTo.Value, target, request.HasTime))
            return null;

        var raw = new Dictionary<string, string>
        {
            ["type"] = AssistantProtocol.Reschedule,
            ["activity"] = existing.Id.ToString(),
            ["planned"] = request.PlannedRaw,
        };
        if (!string.IsNullOrWhiteSpace(request.Reason))
            raw["reason"] = request.Reason;

        return new RowDraft
        {
            Index = request.Index,
            Kind = AssistantProtocol.Reschedule,
            Title = Texts.Format(App.Translations.Proposals.MoveExisting, existing.Name,
                existing.PlannedTo.HasValue
                    ? " " + Texts.Format(App.Translations.Actions.WasPlanned, existing.PlannedTo.Value.ToString("d. M. yyyy HH:mm", CultureInfo.InvariantCulture))
                    : "",
                target.ToString("d. M. yyyy HH:mm", CultureInfo.InvariantCulture)),
            Reason = request.Reason,
            Message = string.Join("; ", o.Notes ?? new List<string>()),
            RawJson = JsonSerializer.Serialize(raw),
            Status = ProposalStatus.PROPOSED,
            Activity = existing,
        };
    }

    private static bool Repeats(ActivityProposal kept, RowDraft draft, Func<string, string> canonical = null)
    {
        if (kept.Kind == draft.Kind && string.Equals((kept.Title ?? "").Trim(), Clip(draft.Title, 400).Trim(), StringComparison.Ordinal))
            return true;
        if (kept.Kind == draft.Kind && Signature(kept.RawJson, canonical) != null && Signature(kept.RawJson, canonical) == Signature(draft.RawJson, canonical))
            return true;
        if (kept.Status != ProposalStatus.CONFIRMED)
            return false;
        if (draft.Activity != null && kept.Activity != null && kept.Activity.Id == draft.Activity.Id)
            return true;
        return draft.Deal != null && kept.Deal != null && kept.Deal.Id == draft.Deal.Id;
    }

    internal static bool IsDecided(AppDatabase db, Activity step, ActionRequest action)
    {
        var decided = RowsOf(db, step)
            .Where(row => row.Status == ProposalStatus.CONFIRMED || row.Status == ProposalStatus.DISMISSED).ToList();
        if (decided.Any(row => SameAction(row.Kind, row.RawJson, action)))
            return true;

        if (action?.Type != AssistantProtocol.CreateActivity || !decided.Any(row => row.Kind == AssistantProtocol.CreateActivity))
            return false;
        var canonical = DocumentIds(db, step);
        return canonical != null && decided.Any(row => SameAction(row.Kind, row.RawJson, action, canonical));
    }

    internal static bool SameAction(string kind, string rawJson, ActionRequest action, Func<string, string> canonical = null)
    {
        if (action == null || kind != action.Type)
            return false;
        var signature = Signature(rawJson, canonical);
        if (signature == null)
            return false;
        if (signature == Signature(action.RawJson, canonical))
            return true;
        return (action.Type == AssistantProtocol.CreateMeeting || action.Type == AssistantProtocol.CreateCall)
            && action.Planned.HasValue
            && AssistantProtocol.ParseAction(rawJson, 0, out _)?.Planned == action.Planned;
    }

    public static string Confirm(AppDatabase db, ActivityProposal proposal, AppUser actor)
    {
        if (proposal == null)
            return App.Translations.Proposals.NoProposal;

        using (Texts.For(proposal.Step?.Tenant))
            return ConfirmInScope(db, proposal, actor);
    }

    private static string ConfirmInScope(AppDatabase db, ActivityProposal proposal, AppUser actor)
    {
        if (proposal.Status != ProposalStatus.PROPOSED)
            return Texts.Format(App.Translations.Proposals.AlreadyDecided, proposal?.Status?.Name);

        var step = proposal.Step;
        var isCallDirect = CallEvidenceRunner.IsCall(step);
        if (step == null || ActivityUtils.IsCancelled(step) || (!isCallDirect && step.ActivityState != ActivityState.NEW))
            return App.Translations.Proposals.StepClosed;

        var ctx = ContextFor(db, step, actor, proposeOnly: false);
        if (ctx == null)
            return Refuse(db, proposal, App.Translations.Proposals.NoCallOrDeal);

        var request = AssistantProtocol.ParseAction(proposal.RawJson, (int)proposal.Index, out var error);
        if (request == null)
            return Refuse(db, proposal, error);
        SmartActivityEngine.NormalizeCommitmentAction(request);

        var siblings = RowsOf(db, step).Where(r => r.Id != proposal.Id).ToList();

        if (TryIndex(request.Deal, out var dealIndex))
        {
            var dealRow = siblings.FirstOrDefault(r => r.Index == dealIndex);
            if (dealRow != null && dealRow.Status == ProposalStatus.DISMISSED)
                return Refuse(db, proposal, Texts.Format(App.Translations.Proposals.DealDismissed, dealIndex));
            if (dealRow != null && dealRow.Status == ProposalStatus.PROPOSED && dealRow.Kind == AssistantProtocol.CreateDeal)
            {
                Confirm(db, dealRow, actor);
                if (dealRow.Status != ProposalStatus.CONFIRMED && dealRow.Status != ProposalStatus.EXISTS)
                    return Refuse(db, proposal, Texts.Format(App.Translations.Proposals.DealCouldNotBeCreated, dealIndex, dealRow.Message));
            }
        }

        var earlier = Placeholders(ctx, siblings, request.Index);
        var outcome = AssistantActions.ExecuteOne(ctx, request, earlier);
        var notes = string.Join("; ", outcome.Notes);

        if (outcome.Pending)
        {
            proposal.Message = outcome.Refusal ?? "";
            db.SaveChangesWithoutEventPropagation();
            return Texts.Format(App.Translations.Proposals.NotYet, outcome.Refusal);
        }

        if (outcome.Done)
        {
            proposal.Status = ProposalStatus.CONFIRMED;
            if (outcome.Created != null)
                proposal.Activity = outcome.Created;
            if (outcome.CreatedDeal != null)
                proposal.Deal = outcome.CreatedDeal;

            var made = outcome.CreatedDocument != null ? ": " + AssistantActions.DocumentLabel(outcome.CreatedDocument) : "";
            proposal.Message = Clip(Decided(App.Translations.Proposals.Confirmed, actor) + made + (notes.Length > 0 ? "; " + notes : ""), 400);
            db.SaveChangesWithoutEventPropagation();
            return Texts.Format(App.Translations.Proposals.Done, (outcome.Description ?? proposal.Title) + (notes.Length > 0 ? " (" + notes + ")" : ""));
        }

        if (outcome.AlreadyThere)
        {

            proposal.Status = ProposalStatus.EXISTS;
            proposal.Activity = outcome.Existing ?? proposal.Activity;
            proposal.Deal = outcome.ExistingDeal ?? proposal.Deal;
            proposal.Message = Clip(outcome.Refusal ?? "", 400);
            db.SaveChangesWithoutEventPropagation();
            return Texts.Format(App.Translations.Proposals.AlreadyThere, outcome.Refusal);
        }

        return Refuse(db, proposal, string.IsNullOrWhiteSpace(notes) ? outcome.Refusal : outcome.Refusal + "; " + notes);
    }

    public static string Dismiss(AppDatabase db, ActivityProposal proposal, AppUser actor)
    {
        if (proposal == null)
            return App.Translations.Proposals.NoProposal;
        using (Texts.For(proposal.Step?.Tenant))
        {
            if (proposal.Status != ProposalStatus.PROPOSED)
                return Texts.Format(App.Translations.Proposals.AlreadyDecided, proposal?.Status?.Name);

            proposal.Status = ProposalStatus.DISMISSED;
            proposal.Message = Decided(App.Translations.Proposals.Dismissed, actor);
            db.SaveChangesWithoutEventPropagation();
            return Texts.Format(App.Translations.Proposals.DismissedRow, proposal.Title);
        }
    }

    public static string ConfirmMany(AppDatabase db, IEnumerable<ActivityProposal> proposals, AppUser actor) =>
        Many(proposals, p =>
        {

            var fresh = db.ActivityProposalSet.FirstOrDefault(x => x.Id == p.Id) ?? p;
            return fresh.Status == ProposalStatus.PROPOSED ? Confirm(db, fresh, actor) : null;
        });

    public static string DismissMany(AppDatabase db, IEnumerable<ActivityProposal> proposals, AppUser actor) =>
        Many(proposals, p => p.Status == ProposalStatus.PROPOSED ? Dismiss(db, p, actor) : null);

    private static string Many(IEnumerable<ActivityProposal> proposals, Func<ActivityProposal, string> decide)
    {
        var lines = (proposals ?? Enumerable.Empty<ActivityProposal>())
            .OrderBy(p => p.Index == 0 ? long.MaxValue : p.Index)
            .Select(p => decide(p))
            .Where(line => line != null)
            .ToList();
        return lines.Count == 0 ? App.Translations.Proposals.NothingToDecide : string.Join("\n", lines);
    }

    internal static int DismissPending(AppDatabase db, Activity step)
    {
        var rows = RowsOf(db, step).Where(r => r.Status == ProposalStatus.PROPOSED).ToList();
        var message = Texts.In(step?.Tenant, () => App.Translations.Proposals.DismissedOnClose);
        foreach (var row in rows)
        {
            row.Status = ProposalStatus.DISMISSED;
            row.Message = message;
        }
        if (rows.Count > 0)
            db.SaveChangesWithoutEventPropagation();
        return rows.Count;
    }

    private static List<AssistantActions.ActionOutcome> Placeholders(AssistantActions.ActionContext ctx,
        List<ActivityProposal> siblings, int index)
    {
        var list = new List<AssistantActions.ActionOutcome>();
        for (var i = 1; i < index; i++)
        {
            var row = siblings.FirstOrDefault(r => r.Index == i);
            if (row == null)
            {
                list.Add(AssistantActions.Placeholder(new ActionRequest { Index = i }, null, null, null, null, false,
                    Texts.Format(App.Translations.Proposals.NotAmongProposals, i), false, null));
                continue;
            }

            var request = AssistantProtocol.ParseAction(row.RawJson, i, out _) ?? new ActionRequest { Index = i, Type = row.Kind };

            var isDocument = request.Type == AssistantProtocol.CreateActivity
                && ProductKnowledge.Resolve(ctx.Catalog, request.Template)?.Kind == "document";
            var dealProduct = request.Type == AssistantProtocol.CreateDeal ? ProductKnowledge.ResolveProduct(ctx.Products, request.Product) : null;

            var document = isDocument && row.Activity == null
                    && (row.Status == ProposalStatus.CONFIRMED || row.Status == ProposalStatus.EXISTS)
                ? AssistantActions.DocumentOf(ctx, request, list)
                : null;

            if (row.Status == ProposalStatus.CONFIRMED)
                list.Add(AssistantActions.Placeholder(request, row.Activity, row.Deal, null, null, false, null, isDocument, dealProduct,
                    createdDocument: document));
            else if (row.Status == ProposalStatus.EXISTS)
                list.Add(AssistantActions.Placeholder(request, null, null, row.Activity, row.Deal, false, row.Message, isDocument, dealProduct,
                    existingDocument: document));
            else if (row.Status == ProposalStatus.PROPOSED)
                list.Add(AssistantActions.Placeholder(request, null, null, null, null, true, null, isDocument, dealProduct));
            else
                list.Add(AssistantActions.Placeholder(request, null, null, null, null, false,
                    row.Status == ProposalStatus.DISMISSED ? App.Translations.Proposals.WasDismissed : App.Translations.Proposals.WasRefused,
                    isDocument, dealProduct));
        }
        return list;
    }

    private static string Refuse(AppDatabase db, ActivityProposal proposal, string why)
    {
        proposal.Status = ProposalStatus.REFUSED;
        proposal.Message = Clip(why ?? "", 400);
        db.SaveChangesWithoutEventPropagation();
        return Texts.Format(App.Translations.Proposals.NotDoneRow, why);
    }

    private static bool TryIndex(string raw, out int n)
    {
        n = 0;
        var key = (raw ?? "").Trim();
        return key.StartsWith("$") && int.TryParse(key.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out n) && n > 0;
    }

    private static string Decided(string what, AppUser actor)
    {
        var when = DateTime.Now.ToString("d. M. yyyy HH:mm", CultureInfo.InvariantCulture);
        return actor == null
            ? Texts.Format(App.Translations.Proposals.DecidedAt, what, when)
            : Texts.Format(App.Translations.Proposals.DecidedBy, what, actor.Name, when);
    }

    private static string Label(ActionRequest request) =>
        $"{AssistantActions.TypeLabel(request.Type)} {request.Name ?? request.Template ?? request.Product ?? request.Activity ?? ""}".Trim();

    internal static string Signature(string rawJson, Func<string, string> canonical = null)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return null;
        var r = AssistantProtocol.ParseAction(rawJson, 0, out _);
        if (r == null)
            return null;
        string IdOnly(string v) => v != null && Guid.TryParse(v.Trim(), out _) ? v.Trim() : "";
        var template = (r.Template ?? "").Trim();
        if (canonical != null && template.Length > 0)
            template = (canonical(template) ?? template).Trim();
        return string.Join("|", r.Type ?? "", template, (r.Name ?? "").Trim(), (r.PlannedRaw ?? "").Trim(),
            (r.Activity ?? "").Trim(), (r.Product ?? "").Trim(), IdOnly(r.After), IdOnly(r.Deal));
    }

    private static Func<string, string> DocumentIds(AppDatabase db, Activity step)
    {
        try
        {
            return ProductKnowledge.DocumentIdMap(db, step?.Deal?.Tenant ?? step?.Tenant);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"ActivityProposals: the document templates of the old document steps could not be read ({ex.Message}).");
            return null;
        }
    }

    private static string Clip(string text, int max)
    {
        var t = text ?? "";
        return t.Length <= max ? t : t.Substring(0, max - 1) + "…";
    }

    public const int CommitmentExpiryDays = 7;

    public static int DismissAll(AppDatabase db, Activity step, AppUser actor = null)
    {
        if (db == null || step == null)
            return 0;

        var isCall = CallEvidenceRunner.IsCall(step);
        var hostIds = new List<Guid> { step.Id };
        var legacyChildren = isCall
            ? db.ActivitySet.Where(a => a.PreviousActivity == step && a.ActivityState != ActivityState.CANCEL).ToList()
                .Where(a => StepRunner.IsCommitmentsStep(a.DefaultActivity)).ToList()
            : new List<Activity>();
        hostIds.AddRange(legacyChildren.Select(c => c.Id));

        var pending = db.ActivityProposalSet
            .Where(p => p.Step != null && hostIds.Contains(p.Step.Id) && p.Status == ProposalStatus.PROPOSED)
            .ToList();

        foreach (var row in pending)
        {
            row.Status = ProposalStatus.DISMISSED;
            row.Message = Decided("dismissed", actor);
        }

        if (!isCall && step.ActivityState == ActivityState.NEW && step.CanChangeState(ActivityState.CLOSE))
            step.ActivityState = ActivityState.CLOSE;
        foreach (var child in legacyChildren)
            if (child.ActivityState == ActivityState.NEW && child.CanChangeState(ActivityState.CLOSE))
                child.ActivityState = ActivityState.CLOSE;

        db.SaveChangesWithoutEventPropagation();
        return pending.Count;
    }

    public static string ExpireStaleCommitments(AppDatabase db, DateTime? now = null)
    {
        if (db == null) return "no database";
        var cutoff = (now ?? DateTime.Now).AddDays(-CommitmentExpiryDays);

        var expiredProposals = 0;
        var closedSteps = 0;

        var staleProposals = db.ActivityProposalSet
            .Where(p => p.Status == ProposalStatus.PROPOSED && p.DateCreated < cutoff)
            .ToList();
        foreach (var p in staleProposals)
        {
            p.Status = ProposalStatus.DISMISSED;
            p.Message = $"Expired automatically after {CommitmentExpiryDays} days.";
            expiredProposals++;
        }

        var staleSteps = db.ActivitySet
            .Where(a => a.ActivityState == ActivityState.NEW && a.DateCreated < cutoff && a.DefaultActivity != null)
            .ToList()
            .Where(a => StepRunner.IsCommitmentsStep(a.DefaultActivity))
            .ToList();

        foreach (var step in staleSteps)
        {
            if (step.CanChangeState(ActivityState.CLOSE))
            {
                step.ActivityState = ActivityState.CLOSE;
                closedSteps++;
            }
        }

        if (closedSteps > 0 || expiredProposals > 0)
            db.SaveChangesWithoutEventPropagation();

        return closedSteps == 0 && expiredProposals == 0
            ? "no stale commitments"
            : $"expired {expiredProposals} proposal(s) across {closedSteps} commitments step(s)";
    }
}
