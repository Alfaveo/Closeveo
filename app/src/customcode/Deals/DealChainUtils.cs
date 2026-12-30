namespace Closeveo;

public static class DealChainUtils
{

    public const double WB = 230, HB = 96;
    public const double WS = 170, HS = 56;
    public const double GX = 110;
    public const double GY = 22, GYS = 10;
    public const double HEAD = 30;
    public const double BAND = 34;
    public const double ML = 24, MT = 30, MR = 40, MB = 24;

    public enum Origin { Inquiry, Manual, StageEntry, Rule, Implicit, Webhook, Booking, External, Step, Unknown }

    public enum EdgeKind { Rule, Implicit, Manual, Booking, Step, External, Unknown }

    public enum StepStatus { None, Todo, Waiting, Running, Done, Failed, Cancelled }

    public sealed class RuleFact
    {
        public string StateCode = "";
        public HashSet<Guid> Targets = new HashSet<Guid>();

        public HashSet<Guid> Documents = new HashSet<Guid>();
    }

    public sealed class ChainNode
    {
        public Guid Id;

        public string Token = "";
        public string Name = "";

        public string ShortName = "";
        public string TypeCode = "";
        public string TypeLabel = "";
        public string StateCode = "";
        public string StateLabel = "";
        public string Url = "";
        public DateTime Created;
        public DateTime? PlannedTo;
        public string AssignedTo = "";
        public string CreatedBy = "";
        public bool IsStep;
        public bool IsSystem;
        public bool Cancelled;
        public bool HasOutput;
        public string StepOperationCode = "";
        public string StepLabel = "";
        public string Error = "";
        public StepStatus Step = StepStatus.None;
        public Origin Origin = Origin.Unknown;
        public string OriginLabel = "";
        public string OriginDetail = "";
        public string TemplateName = "";
        public string DocumentNumber = "";
        public Guid? ParentId;

        public string ExternalParentName = "";
        public List<Guid> ChildIds = new List<Guid>();

        public Guid? OwnerId;

        public int Depth;

        public int Col;

        public int Track;
        public double X, Y;
        public double W = WB, H = HB;
    }

    public sealed class ChainEdge
    {
        public Guid FromId;
        public Guid ToId;
        public EdgeKind Kind = EdgeKind.Unknown;

        public string Code = "";

        public string Key = "OTHER";
        public string Label = "";

        public bool Ambiguous;
    }

    public sealed class ChainModel
    {
        public string DealName = "";
        public string EmptyMessage = "";
        public List<ChainNode> Nodes = new List<ChainNode>();
        public List<ChainEdge> Edges = new List<ChainEdge>();

        public List<string> UsedKeys = new List<string>();
        public List<string> Warnings = new List<string>();
        public int BusinessCount, StepCount, SystemCount, CancelledCount, LaneCount;
        public double CanvasW, CanvasH;

        public List<ChainColumn> Columns = new List<ChainColumn>();

        public double BandSeparatorY;
    }

    public sealed class ChainColumn
    {
        public int Index;
        public double X;

        public string Label = "";
        public DateTime? When;
    }

    private static readonly Dictionary<string, System.Func<string>> TypeLabels = new Dictionary<string, System.Func<string>>(StringComparer.OrdinalIgnoreCase)
    {
        ["PhoneCall"] = () => App.Translations.Chain.TypeCall,
        ["Meeting"] = () => App.Translations.Chain.TypeMeeting,
        ["OutgoingEmail"] = () => App.Translations.Chain.TypeOutgoingEmail,
        ["IncomingEmail"] = () => App.Translations.Chain.TypeIncomingEmail,
        ["Task"] = () => App.Translations.Chain.TypeTask,
        ["Note"] = () => App.Translations.Chain.TypeNote,
        ["Document"] = () => App.Translations.Chain.TypeOffer,
        ["File"] = () => App.Translations.Chain.TypeFile,
        ["API"] = () => App.Translations.Chain.TypeApi,
        ["Generic"] = () => App.Translations.Chain.TypeGeneric,
    };

    private static readonly Dictionary<string, System.Func<string>> StateLabels = new Dictionary<string, System.Func<string>>(StringComparer.OrdinalIgnoreCase)
    {
        ["NEW"] = () => App.Translations.Chain.StateTodo,
        ["NEXT"] = () => App.Translations.Chain.StateNext,
        ["STAY"] = () => App.Translations.Chain.StateRepeat,
        ["CLOSE"] = () => App.Translations.Chain.StateDone,
        ["NORESPONSE"] = () => App.Translations.Chain.StateNoResponse,
        ["LOST"] = () => App.Translations.Chain.StateLost,
        ["WON"] = () => App.Translations.Chain.StateWon,
        ["CANCEL"] = () => App.Translations.Chain.StateCancelled,
        ["SEND"] = () => App.Translations.Chain.StateSent,
        ["AI"] = () => App.Translations.Chain.StateAi,
    };

    private static readonly Dictionary<string, System.Func<string>> StepLabels = new Dictionary<string, System.Func<string>>(StringComparer.OrdinalIgnoreCase)
    {
        ["AUDIO_TRANSCRIPT"] = () => App.Translations.Chain.StepTranscript,
        ["AI_CALL_SUMMARY"] = () => App.Translations.Chain.StepSummary,
        ["AI_ASSESSMENT"] = () => App.Translations.Chain.StepAssessment,
        ["DOCUMENT_FILL"] = () => App.Translations.Chain.StepDocument,
        ["PROPAGATE_DEAL_DESCRIPTION"] = () => App.Translations.Chain.StepDealDescription,
        ["AI_WRITE"] = () => App.Translations.Chain.StepAiText,
    };

    private static readonly Dictionary<string, int> StateRank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["NEXT"] = 1,
        ["STAY"] = 2,
        ["NORESPONSE"] = 3,
        ["CLOSE"] = 4,
        ["WON"] = 5,
        ["LOST"] = 6,
        ["CANCEL"] = 7,
        ["SEND"] = 8,
        ["NEW"] = 9,
        ["AI"] = 10,
    };

    public static string TypeLabelOf(string code)
        => !string.IsNullOrWhiteSpace(code) && TypeLabels.TryGetValue(code, out var l) ? l() : App.Translations.Chain.TypeGeneric;

    public static string StateLabelOf(string code)
        => !string.IsNullOrWhiteSpace(code) && StateLabels.TryGetValue(code, out var l) ? l() : (code ?? "");

    public static string StepLabelOf(string code)
        => !string.IsNullOrWhiteSpace(code) && StepLabels.TryGetValue(code, out var l) ? l() : App.Translations.Chain.StepFallback;

    public static string Key(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "OTHER";
        var chars = code.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray();
        return chars.Length == 0 ? "OTHER" : new string(chars);
    }

    public static string Tok(Guid id) => "a" + id.ToString("N");

    public sealed class StepFacts
    {
        public bool Cancelled;
        public bool AiRunning;
        public bool Waiting;
        public bool HasOutput;
        public bool Closed;
        public bool HasError;
    }

    public static StepStatus StepStatusOf(StepFacts f)
    {
        if (f == null) return StepStatus.None;
        if (f.Cancelled) return StepStatus.Cancelled;
        if (f.AiRunning) return StepStatus.Running;
        if (f.Waiting && f.HasError && !f.HasOutput) return StepStatus.Failed;
        if (f.Waiting) return StepStatus.Waiting;
        if (f.Closed || f.HasOutput) return StepStatus.Done;
        return StepStatus.Todo;
    }

    public sealed class OriginFacts
    {
        public bool IsStep;
        public bool HasParent;
        public EdgeKind ParentEdge = EdgeKind.Unknown;
        public bool IsInquiryEntry;
        public string InquirySourceName = "";
        public bool HasVoipCallId;
        public bool HasMeetingId;
        public bool HasBooking;
        public bool IsStageEntry;
        public string StageName = "";
        public string DealStageCode = "";
        public bool HasTemplate;
        public string ExternalParentName = "";
    }

    public static Origin ClassifyOrigin(OriginFacts f, out string label)
    {
        label = "";
        if (f == null) { label = "?"; return Origin.Unknown; }

        if (f.IsStep) { label = App.Translations.Chain.EngineStep; return Origin.Step; }

        if (f.HasParent)
        {
            switch (f.ParentEdge)
            {
                case EdgeKind.Rule: label = "AI"; return Origin.Rule;
                case EdgeKind.Implicit: label = "AI"; return Origin.Implicit;
                case EdgeKind.Manual: label = App.Translations.Chain.BadgeManual; return Origin.Manual;
                case EdgeKind.Booking: label = "cal.com"; return Origin.Booking;
                default: label = App.Translations.Chain.BadgeFollowUp; return Origin.Rule;
            }
        }

        if (f.IsInquiryEntry)
        {
            label = string.IsNullOrWhiteSpace(f.InquirySourceName) ? App.Translations.Chain.BadgeFromInquiry : f.InquirySourceName;
            return Origin.Inquiry;
        }
        if (f.HasVoipCallId) { label = "PBX"; return Origin.Webhook; }
        if (f.HasMeetingId) { label = "Fireflies"; return Origin.Webhook; }
        if (f.HasBooking) { label = "cal.com"; return Origin.Booking; }
        if (f.IsStageEntry)
        {
            label = string.IsNullOrWhiteSpace(f.StageName) ? App.Translations.Chain.BadgeStageEntry : Texts.Format(App.Translations.Chain.BadgeStage, f.StageName);
            return Origin.StageEntry;
        }

        if (!string.IsNullOrWhiteSpace(f.DealStageCode) && f.DealStageCode != "0NONE") { label = App.Translations.Chain.BadgeManual; return Origin.Manual; }
        if (!f.HasTemplate) { label = App.Translations.Chain.BadgeManual; return Origin.Manual; }
        if (!string.IsNullOrWhiteSpace(f.ExternalParentName)) { label = App.Translations.Chain.BadgeOtherDeal; return Origin.External; }

        label = App.Translations.Chain.BadgeImport;
        return Origin.Unknown;
    }

    public sealed class EdgeFacts
    {
        public bool ChildIsStep;
        public StepStatus ChildStep;
        public string ChildStepLabel = "";

        public bool ChildIsDocument;
        public Guid? ChildTemplateId;
        public List<RuleFact> ParentRules = new List<RuleFact>();
        public string ParentStateCode = "";

        public string ChildPreviousStateCode = "";
        public bool ChildIsImplicitStep;
        public string ChildDealStageCode = "";
        public bool ChildHasTemplate;
        public bool ChildHasBooking;
    }

    public static ChainEdge ReconstructEdge(Guid fromId, Guid toId, EdgeFacts f)
    {
        var e = new ChainEdge { FromId = fromId, ToId = toId };
        if (f == null) { e.Key = "OTHER"; e.Label = "?"; return e; }

        if (f.ChildIsStep)
        {
            e.Kind = EdgeKind.Step;
            e.Label = string.IsNullOrWhiteSpace(f.ChildStepLabel) ? "step" : f.ChildStepLabel;
            e.Key = f.ChildStep == StepStatus.Done ? "STEPDONE"
                  : f.ChildStep == StepStatus.Failed ? "STEPFAIL" : "STEP";
            return e;
        }

        var matches = f.ChildTemplateId.HasValue && f.ParentRules != null
            ? f.ParentRules.Where(r => (f.ChildIsDocument ? r.Documents : r.Targets)?.Contains(f.ChildTemplateId.Value) == true).ToList()
            : new List<RuleFact>();

        if (matches.Count > 0)
        {
            RuleFact pick;
            if (matches.Count == 1)
            {
                pick = matches[0];
            }
            else
            {

                pick = matches.FirstOrDefault(r => Same(r.StateCode, f.ParentStateCode))
                    ?? matches.FirstOrDefault(r => Same(r.StateCode, f.ChildPreviousStateCode))
                    ?? matches.OrderBy(r => StateRank.TryGetValue(r.StateCode ?? "", out var rank) ? rank : 50).First();
                e.Ambiguous = true;
            }
            e.Kind = EdgeKind.Rule;
            e.Code = pick.StateCode ?? "";
            e.Key = Key(e.Code);
            e.Label = StateLabelOf(e.Code) + (e.Ambiguous ? " ?" : "");
            return e;
        }

        if (f.ChildIsDocument)
        {
            e.Kind = EdgeKind.Rule;
            return e;
        }

        if (f.ChildIsImplicitStep)
        {
            e.Kind = EdgeKind.Implicit;
            e.Key = "IMPLICIT";
            e.Label = "automatic";
            return e;
        }
        if (!f.ChildHasTemplate
            || (!string.IsNullOrWhiteSpace(f.ChildDealStageCode) && f.ChildDealStageCode != "0NONE"))
        {
            e.Kind = EdgeKind.Manual;
            e.Key = "MANUAL";
            e.Label = "manual";
            return e;
        }
        if (f.ChildHasBooking)
        {
            e.Kind = EdgeKind.Booking;
            e.Key = "BOOKING";
            e.Label = "booking";
            return e;
        }

        e.Key = "OTHER";
        e.Label = "?";
        return e;
    }

    private static bool Same(string a, string b)
        => !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public static void Layout(ChainModel model)
    {
        if (model == null || model.Nodes.Count == 0)
            return;

        var byId = model.Nodes.ToDictionary(n => n.Id);
        var when = model.Nodes.ToDictionary(n => n.Id, n => n.PlannedTo ?? n.Created);

        foreach (var n in model.Nodes)
            n.ChildIds = n.ChildIds.OrderBy(c => when.TryGetValue(c, out var o) ? o : DateTime.MaxValue).ToList();

        SetDepths(model, byId);

        foreach (var n in model.Nodes)
            n.OwnerId = n.IsStep ? OwnerOf(n, byId) : null;

        var timeline = model.Nodes.Where(n => !n.IsStep || !n.OwnerId.HasValue).ToList();
        var timelineIds = new HashSet<Guid>(timeline.Select(n => n.Id));
        var ordered = TimeTopoOrder(timeline, byId, timelineIds, when);

        var next = 0;
        foreach (var n in ordered)
        {
            var parent = TimelineParent(n, byId, timelineIds);
            var earliest = parent != null ? parent.Col + 1 : 0;
            n.Col = Math.Max(next, earliest);
            next = n.Col + 1;
        }

        foreach (var n in model.Nodes)
            if (n.IsStep && n.OwnerId.HasValue && byId.TryGetValue(n.OwnerId.Value, out var owner))
                n.Col = owner.Col;

        var busyUntil = new List<int>();
        var continued = new HashSet<Guid>();
        var lastCol = SubtreeLastColumn(model, byId);

        foreach (var n in ordered)
        {
            var parent = TimelineParent(n, byId, timelineIds);
            if (parent != null && continued.Add(parent.Id))
            {
                n.Track = parent.Track;
            }
            else
            {
                var track = 0;
                while (track < busyUntil.Count && busyUntil[track] >= n.Col) track++;
                if (track == busyUntil.Count) busyUntil.Add(-1);
                n.Track = track;
            }

            var until = lastCol.TryGetValue(n.Id, out var l) ? l : n.Col;
            if (busyUntil[n.Track] < until) busyUntil[n.Track] = until;
        }
        model.LaneCount = busyUntil.Count;

        var stepRows = new Dictionary<int, int>();
        var steps = model.Nodes.Where(n => n.IsStep && n.OwnerId.HasValue)
            .OrderBy(n => n.Col).ThenBy(n => n.Depth).ThenBy(n => when[n.Id]).ToList();
        foreach (var s in steps)
        {
            stepRows.TryGetValue(s.Col, out var row);
            s.Track = row;
            stepRows[s.Col] = row + 1;
        }

        var pitch = WB + GX;
        var bandTop = MT + HEAD;
        var trackCount = Math.Max(1, model.LaneCount);
        var bandBottom = bandTop + trackCount * HB + (trackCount - 1) * GY;

        var stepTop = bandBottom + BAND;
        var stepRowCount = stepRows.Count == 0 ? 0 : stepRows.Values.Max();
        model.BandSeparatorY = stepRowCount == 0 ? 0 : bandBottom + BAND / 2;

        var maxCol = 0;
        foreach (var n in model.Nodes)
        {
            if (n.Col > maxCol) maxCol = n.Col;
            n.X = ML + n.Col * pitch;
            n.Y = n.IsStep && n.OwnerId.HasValue
                ? stepTop + n.Track * (HS + GYS)
                : bandTop + n.Track * (HB + GY);
        }

        var lastLabel = "";
        for (var c = 0; c <= maxCol; c++)
        {
            var here = model.Nodes.Where(n => n.Col == c && (!n.IsStep || !n.OwnerId.HasValue))
                .OrderBy(n => n.Track).FirstOrDefault();
            var moment = here != null ? when[here.Id] : (DateTime?)null;
            var label = moment.HasValue ? moment.Value.ToString("d. M. yyyy") : "";
            var column = new ChainColumn
            {
                Index = c,
                X = ML + c * pitch,
                When = moment,
                Label = label == lastLabel ? "" : label,
            };
            if (!string.IsNullOrEmpty(label)) lastLabel = label;
            model.Columns.Add(column);
        }

        model.CanvasW = ML + maxCol * pitch + WB + MR;
        model.CanvasH = (stepRowCount > 0 ? stepTop + stepRowCount * HS + (stepRowCount - 1) * GYS : bandBottom) + MB;
    }

    private static void SetDepths(ChainModel model, Dictionary<Guid, ChainNode> byId)
    {
        foreach (var n in model.Nodes)
        {
            var depth = 0;
            var current = n;
            var seen = new HashSet<Guid> { n.Id };
            while (current.ParentId.HasValue && byId.TryGetValue(current.ParentId.Value, out var parent)
                   && seen.Add(parent.Id) && depth < MaxWalk)
            {
                depth++;
                current = parent;
            }
            n.Depth = depth;
        }
    }

    private static Guid? OwnerOf(ChainNode step, Dictionary<Guid, ChainNode> byId)
    {
        var current = step;
        var seen = new HashSet<Guid> { step.Id };
        for (var i = 0; i < MaxWalk; i++)
        {
            if (!current.ParentId.HasValue || !byId.TryGetValue(current.ParentId.Value, out var parent)
                || !seen.Add(parent.Id))
                return null;
            if (!parent.IsStep)
                return parent.Id;
            current = parent;
        }
        return null;
    }

    private static ChainNode TimelineParent(ChainNode node, Dictionary<Guid, ChainNode> byId,
        HashSet<Guid> timelineIds)
    {
        var current = node;
        var seen = new HashSet<Guid> { node.Id };
        for (var i = 0; i < MaxWalk; i++)
        {
            if (!current.ParentId.HasValue || !byId.TryGetValue(current.ParentId.Value, out var parent)
                || !seen.Add(parent.Id))
                return null;
            if (timelineIds.Contains(parent.Id))
                return parent;
            current = parent;
        }
        return null;
    }

    private static List<ChainNode> TimeTopoOrder(List<ChainNode> timeline, Dictionary<Guid, ChainNode> byId,
        HashSet<Guid> timelineIds, Dictionary<Guid, DateTime> when)
    {
        var pending = timeline.OrderBy(n => when[n.Id]).ThenBy(n => n.Name, StringComparer.Ordinal).ToList();
        var placed = new HashSet<Guid>();
        var result = new List<ChainNode>(pending.Count);

        while (pending.Count > 0)
        {
            var ready = pending.FirstOrDefault(n =>
            {
                var parent = TimelineParent(n, byId, timelineIds);
                return parent == null || placed.Contains(parent.Id);
            });

            if (ready == null)
            {
                result.AddRange(pending);
                break;
            }

            result.Add(ready);
            placed.Add(ready.Id);
            pending.Remove(ready);
        }

        return result;
    }

    private static Dictionary<Guid, int> SubtreeLastColumn(ChainModel model, Dictionary<Guid, ChainNode> byId)
    {
        var last = model.Nodes.ToDictionary(n => n.Id, n => n.Col);

        foreach (var n in model.Nodes.OrderByDescending(x => x.Depth))
        {
            var current = n;
            var seen = new HashSet<Guid> { n.Id };
            while (current.ParentId.HasValue && byId.TryGetValue(current.ParentId.Value, out var parent)
                   && seen.Add(parent.Id))
            {
                if (last[parent.Id] < last[current.Id]) last[parent.Id] = last[current.Id];
                current = parent;
            }
        }
        return last;
    }

    private const int MaxWalk = 32;

    public static ChainModel Compute(AppDatabase db, Deal deal, bool includeSystemSteps = true)
    {
        var model = new ChainModel();
        if (db == null || deal == null)
        {
            model.EmptyMessage = App.Translations.Deals.ChainDealNotLoaded;
            return model;
        }

        model.DealName = deal.Name ?? "";
        try
        {
            Build(db, deal, includeSystemSteps, model);
        }
        catch (Exception ex)
        {

            App.Log.Error($"DealChainUtils.Compute: deal '{deal.Name}' failed", ex);
            model.Nodes.Clear();
            model.Edges.Clear();
            model.EmptyMessage = Texts.Format(App.Translations.Deals.ChainNotBuilt, ex.Message);
        }
        return model;
    }

    private static void Build(AppDatabase db, Deal deal, bool includeSystemSteps, ChainModel model)
    {

        var activities = db.ActivitySet
            .Where(a => a.Deal == deal)
            .ToList();

        if (!includeSystemSteps)
            activities = activities.Where(a => a.StepVisibility != StepVisibility.SYSTEM).ToList();

        var documents = db.GeneratedDocumentSet.Where(d => d.Deal == deal && d.Activity == null).ToList();

        if (activities.Count == 0 && documents.Count == 0)
        {
            model.EmptyMessage = App.Translations.Deals.ChainNoActivities;
            return;
        }

        var inSet = new HashSet<Guid>(activities.Select(a => a.Id));

        var rulesOf = new Dictionary<Guid, List<RuleFact>>();
        foreach (var da in activities.Select(a => Nav(() => a.DefaultActivity))
                     .Where(t => t != null).GroupBy(t => t.Id).Select(g => g.First()))
            rulesOf[da.Id] = RulesOf(da);

        var entryTemplates = new HashSet<Guid>();
        var inquirySourceName = "";
        var setting = Nav(() => deal.InquirySource);
        if (setting != null)
        {
            inquirySourceName = setting.Name ?? "";
            foreach (var t in InquiryUtils.EntryTemplatesOf(setting))
                if (t != null) entryTemplates.Add(t.Id);
        }

        var stageTemplates = new Dictionary<Guid, string>();
        foreach (var s in db.DealSettingSet.Where(x => !x.Archived).ToList())
        {
            var t = Nav(() => s.DefaultActivity);
            if (t != null && !stageTemplates.ContainsKey(t.Id))
                stageTemplates[t.Id] = Nav(() => s.DealStage)?.Name ?? "";
        }

        var userNames = new Dictionary<Guid, string>();
        foreach (var u in db.AppUserSet.ToList())
        {
            var account = Nav(() => u.Account);
            if (account != null && !userNames.ContainsKey(account.Id))
                userNames[account.Id] = u.Name ?? "";
        }

        var nodes = new Dictionary<Guid, ChainNode>();
        var byActivity = new Dictionary<Guid, Activity>();
        foreach (var a in activities)
        {
            var node = ToNode(a, userNames);
            nodes[node.Id] = node;
            byActivity[node.Id] = a;
            model.Nodes.Add(node);
        }
        var cards = documents.ToDictionary(d => d.Id);
        foreach (var d in documents)
        {
            var node = ToNode(d);

            if (d.SourceDocument != null && cards.ContainsKey(d.SourceDocument.Id)) node.ParentId = d.SourceDocument.Id;
            else if (d.SourceActivity != null && inSet.Contains(d.SourceActivity.Id)) node.ParentId = d.SourceActivity.Id;
            nodes[node.Id] = node;
            model.Nodes.Add(node);
        }

        foreach (var node in model.Nodes.Where(n => !cards.ContainsKey(n.Id)))
        {

            var carried = Nav(() => byActivity[node.Id].GeneratedDocument);
            if (carried != null && cards.ContainsKey(carried.Id))
            {
                node.ParentId = carried.Id;
                continue;
            }
            var prev = Nav(() => byActivity[node.Id].PreviousActivity);
            if (prev == null)
                continue;

            if (!inSet.Contains(prev.Id))
            {

                node.ExternalParentName = prev.Name ?? "";
                continue;
            }
            node.ParentId = prev.Id;
        }
        CutCycles(model, nodes);

        foreach (var node in model.Nodes)
            if (node.ParentId.HasValue && nodes.TryGetValue(node.ParentId.Value, out var parent))
                parent.ChildIds.Add(node.Id);

        foreach (var node in model.Nodes)
        {
            if (!node.ParentId.HasValue || !nodes.TryGetValue(node.ParentId.Value, out var parent))
                continue;

            if (cards.TryGetValue(parent.Id, out var from))
            {
                model.Edges.Add(new ChainEdge
                {
                    FromId = parent.Id, ToId = node.Id, Kind = EdgeKind.Rule,
                    Label = from.DocumentNumber ?? "",
                });
                continue;
            }

            if (cards.TryGetValue(node.Id, out var card))
            {
                var sourceTemplate = Nav(() => byActivity[parent.Id].DefaultActivity);
                var edge = ReconstructEdge(parent.Id, node.Id, new EdgeFacts
                {
                    ChildIsDocument = true,
                    ChildTemplateId = Nav(() => card.DocumentTemplate)?.Id,
                    ParentRules = sourceTemplate != null && rulesOf.TryGetValue(sourceTemplate.Id, out var sr)
                        ? sr : new List<RuleFact>(),
                    ParentStateCode = parent.StateCode,
                    ChildHasTemplate = true,
                });
                model.Edges.Add(edge);
                if (!string.IsNullOrWhiteSpace(edge.Label))
                    node.OriginDetail = App.Translations.Chain.ByRule + " · " + Texts.Format(App.Translations.Chain.Outcome, edge.Label);
                continue;
            }

            var child = byActivity[node.Id];
            var parentTemplate = Nav(() => byActivity[parent.Id].DefaultActivity);
            var childTemplate = Nav(() => child.DefaultActivity);

            var facts = new EdgeFacts
            {
                ChildIsStep = node.IsStep,
                ChildStep = node.Step,
                ChildStepLabel = node.StepLabel,
                ChildTemplateId = childTemplate?.Id,
                ParentRules = parentTemplate != null && rulesOf.TryGetValue(parentTemplate.Id, out var pr)
                    ? pr : new List<RuleFact>(),
                ParentStateCode = parent.StateCode,
                ChildPreviousStateCode = Nav(() => child.PreviousActivityState)?.Code ?? "",
                ChildIsImplicitStep = childTemplate != null && childTemplate.ImplicitStep,
                ChildDealStageCode = node.IsStep ? "" : Nav(() => child.DealStage)?.Code ?? "",
                ChildHasTemplate = childTemplate != null,
                ChildHasBooking = !string.IsNullOrWhiteSpace(Nav(() => child.MeetingCalendarId)),
            };

            model.Edges.Add(ReconstructEdge(parent.Id, node.Id, facts));
        }

        var edgeOf = model.Edges.ToDictionary(e => e.ToId);
        foreach (var node in model.Nodes.Where(n => !cards.ContainsKey(n.Id)))
            FillOrigin(node, byActivity[node.Id], edgeOf, entryTemplates, inquirySourceName, stageTemplates);

        model.UsedKeys = model.Edges.Select(e => e.Key).Distinct().OrderBy(k => k).ToList();
        model.BusinessCount = model.Nodes.Count(n => !n.IsStep);
        model.StepCount = model.Nodes.Count(n => n.IsStep);
        model.SystemCount = model.Nodes.Count(n => n.IsSystem);
        model.CancelledCount = model.Nodes.Count(n => n.Cancelled);

        Layout(model);
    }

    private static List<RuleFact> RulesOf(DefaultActivity da)
    {
        var list = new List<RuleFact>();
        ICollection<ActivityRules> rules;

        try { rules = da.ActivityRules; }
        catch (Exception) { return list; }
        if (rules == null) return list;

        foreach (var r in rules)
        {
            var fact = new RuleFact { StateCode = Nav(() => r.ActivityState)?.Code ?? "" };
            ICollection<DefaultActivity> targets;
            try { targets = r.NextActivities; }
            catch (Exception) { targets = null; }
            if (targets != null)
                foreach (var t in targets)
                {
                    if (t == null) continue;
                    fact.Targets.Add(t.Id);

                    var stepTemplate = StepRunner.IsDocumentStep(t) ? Nav(() => t.DocumentTemplate) : null;
                    if (stepTemplate != null) fact.Documents.Add(stepTemplate.Id);
                }

            ICollection<DocumentTemplate> documents;
            try { documents = r.NextTemplates; }
            catch (Exception) { documents = null; }
            if (documents != null)
                foreach (var t in documents)
                    if (t != null) fact.Documents.Add(t.Id);
            list.Add(fact);
        }
        return list;
    }

    private static ChainNode ToNode(GeneratedDocument d)
    {
        var node = new ChainNode
        {
            Id = d.Id,
            Token = Tok(d.Id),
            Name = d.Name ?? "",
            ShortName = d.Name ?? "",
            TypeCode = "Document",
            StateCode = d.DocumentStatus == DocumentStatus.CANCELED ? "CANCEL" : d.DocumentStatus == DocumentStatus.NEW ? "NEW"
                : d.DocumentStatus == DocumentStatus.SIGNED ? "WON" : "CLOSE",
            StateLabel = d.DocumentStatus?.Name ?? "",
            Created = d.DateCreated,
            AssignedTo = Nav(() => d.Owner)?.Name ?? "",
            HasOutput = d.FilledAt.HasValue,
            TemplateName = Nav(() => d.DocumentTemplate)?.Name ?? "",
            DocumentNumber = d.DocumentNumber ?? "",
            Cancelled = d.DocumentStatus == DocumentStatus.CANCELED,
            Origin = d.SourceActivity != null || d.SourceDocument != null ? Origin.Rule : Origin.Manual,
            W = WB,
            H = HB,
        };
        node.TypeLabel = Nav(() => d.DocumentType) is DocumentType type ? DocumentTypeLabels.Of(type.Name) : TypeLabelOf(node.TypeCode);
        try { node.Url = App.Urls.Pages.Document_detail.Generate(d); }
        catch (Exception) {   }
        return node;
    }

    private static ChainNode ToNode(Activity a, Dictionary<Guid, string> userNames)
    {
        var da = Nav(() => a.DefaultActivity);
        var state = Nav(() => a.ActivityState);
        var type = Nav(() => a.Type);
        var isStep = da != null && !StepRunner.IsPlainActivity(da);
        var summary = Nav(() => a.ActivitySummary) ?? "";

        var node = new ChainNode
        {
            Id = a.Id,
            Token = Tok(a.Id),
            Name = a.Name ?? "",
            TypeCode = type?.Code ?? "Generic",
            StateCode = state?.Code ?? "",
            Created = a.DateCreated,
            PlannedTo = a.PlannedTo,
            AssignedTo = Nav(() => a.AssignedTo)?.Name ?? "",
            IsStep = isStep,
            IsSystem = Nav(() => a.StepVisibility) == StepVisibility.SYSTEM,
            HasOutput = !string.IsNullOrWhiteSpace(summary),
            Error = Nav(() => a.ErrorMessage) ?? "",
            TemplateName = da?.Name ?? "",
            DocumentNumber = Nav(() => a.GeneratedDocument)?.DocumentNumber ?? "",
        };

        node.TypeLabel = TypeLabelOf(node.TypeCode);
        node.StateLabel = StateLabelOf(node.StateCode);
        node.Cancelled = node.StateCode == "CANCEL";
        node.W = isStep ? WS : WB;
        node.H = isStep ? HS : HB;

        var createdBy = Nav(() => a.UserCreated);
        if (createdBy != null && userNames.TryGetValue(createdBy.Id, out var who))
            node.CreatedBy = who;

        if (isStep)
        {
            node.StepOperationCode = Nav(() => da.StepOperation)?.Code ?? "";
            node.StepLabel = StepLabelOf(node.StepOperationCode);
            node.Step = StepStatusOf(new StepFacts
            {
                Cancelled = node.Cancelled,
                AiRunning = ActivityStatus.IsAiRunning(a),
                Waiting = a.WaitingForPreviousActivity,
                HasOutput = node.HasOutput,
                Closed = node.StateCode == "CLOSE",
                HasError = !string.IsNullOrWhiteSpace(node.Error),
            });
        }

        node.ShortName = node.Name;
        var dash = node.Name.IndexOf(" - ", StringComparison.Ordinal);
        if (isStep && dash > 0 && dash + 3 < node.Name.Length)
            node.ShortName = node.Name.Substring(dash + 3);

        try { node.Url = App.Urls.Pages.Activity_detail.Generate(a); }
        catch (Exception) {   }

        return node;
    }

    private static void FillOrigin(ChainNode node, Activity a, Dictionary<Guid, ChainEdge> edgeOf,
        HashSet<Guid> entryTemplates, string inquirySourceName, Dictionary<Guid, string> stageTemplates)
    {
        var da = Nav(() => a.DefaultActivity);
        var templateId = da?.Id ?? Guid.Empty;
        var stageName = templateId != Guid.Empty && stageTemplates.TryGetValue(templateId, out var s) ? s : "";

        var facts = new OriginFacts
        {
            IsStep = node.IsStep,
            HasParent = node.ParentId.HasValue,
            ParentEdge = edgeOf.TryGetValue(node.Id, out var edge) ? edge.Kind : EdgeKind.Unknown,
            IsInquiryEntry = templateId != Guid.Empty && entryTemplates.Contains(templateId),
            InquirySourceName = inquirySourceName,
            HasVoipCallId = !string.IsNullOrWhiteSpace(Nav(() => a.VoipCallId)),
            HasMeetingId = !string.IsNullOrWhiteSpace(Nav(() => a.MeetingId)),
            HasBooking = !string.IsNullOrWhiteSpace(Nav(() => a.MeetingCalendarId)),
            IsStageEntry = !string.IsNullOrWhiteSpace(stageName),
            StageName = stageName,
            DealStageCode = Nav(() => a.DealStage)?.Code ?? "",
            HasTemplate = da != null,
            ExternalParentName = node.ExternalParentName,
        };

        node.Origin = ClassifyOrigin(facts, out var label);
        node.OriginLabel = label;
        node.OriginDetail = OriginDetail(node, edge);
    }

    private static string OriginDetail(ChainNode node, ChainEdge edge)
    {
        if (node.IsStep)
        {
            var status = node.Step == StepStatus.Done ? App.Translations.Chain.StatusDone
                : node.Step == StepStatus.Running ? App.Translations.Chain.StatusRunning
                : node.Step == StepStatus.Waiting ? App.Translations.Chain.StatusWaitingInput
                : node.Step == StepStatus.Failed ? App.Translations.Chain.StatusError
                : node.Step == StepStatus.Cancelled ? App.Translations.Chain.StatusCancelled : App.Translations.Chain.StatusTodo;
            return App.Translations.Chain.EngineStep + " · " + node.StepLabel + " · " + status
                 + (node.IsSystem ? " · " + App.Translations.Chain.System : "");
        }

        if (edge != null)
        {
            switch (edge.Kind)
            {
                case EdgeKind.Rule:
                    return App.Translations.Chain.ByRule + " · " + Texts.Format(App.Translations.Chain.Outcome, edge.Label);
                case EdgeKind.Implicit:
                    return App.Translations.Chain.Automatically;
                case EdgeKind.Manual:
                    return App.Translations.Chain.Manually + (string.IsNullOrWhiteSpace(node.CreatedBy) ? "" : " · " + node.CreatedBy);
                case EdgeKind.Booking:
                    return App.Translations.Chain.FromBooking;
            }
        }

        switch (node.Origin)
        {
            case Origin.Inquiry:
                return App.Translations.Chain.EntryFromInquiry + (string.IsNullOrWhiteSpace(node.OriginLabel) ? "" : " \"" + node.OriginLabel + "\"");
            case Origin.Webhook:
                return Texts.Format(App.Translations.Chain.FromWebhook, node.OriginLabel);
            case Origin.Booking:
                return App.Translations.Chain.BookingCalcom;
            case Origin.StageEntry:
                return App.Translations.Chain.StageEntryActivity;
            case Origin.Manual:
                return App.Translations.Chain.Manually + (string.IsNullOrWhiteSpace(node.CreatedBy) ? "" : " · " + node.CreatedBy);
            case Origin.External:
                return Texts.Format(App.Translations.Chain.OtherDealParent, node.ExternalParentName);
        }
        return App.Translations.Chain.OriginUnknown;
    }

    private static void CutCycles(ChainModel model, Dictionary<Guid, ChainNode> nodes)
    {
        foreach (var start in model.Nodes)
        {
            var seen = new HashSet<Guid> { start.Id };
            var path = new List<ChainNode> { start };
            var current = start;

            for (var i = 0; i < MaxWalk; i++)
            {
                if (!current.ParentId.HasValue || !nodes.TryGetValue(current.ParentId.Value, out var parent))
                    break;

                if (!seen.Add(parent.Id))
                {
                    var loop = path.SkipWhile(n => n.Id != parent.Id).ToList();
                    var youngest = loop.OrderByDescending(n => n.Created).First();
                    youngest.ParentId = null;
                    model.Warnings.Add(Texts.Format(App.Translations.Deals.ChainLoopCut, youngest.Name));
                    break;
                }

                path.Add(parent);
                current = parent;
            }
        }
    }

    private static T Nav<T>(Func<T> read) where T : class
    {
        try { return read(); }
        catch (Exception) { return null; }
    }
}
