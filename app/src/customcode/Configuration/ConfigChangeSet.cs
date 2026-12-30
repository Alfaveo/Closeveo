namespace Closeveo;

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

public static class ConfigChangeSet
{
    public const string RecordMarker = "@@@RECORD";
    public const string TextMarker = "@@@TEXT";
    public const string EditMarker = "@@@EDIT";

    public const int MaxRecords = 12;

    public const string KindActivity = "activity";
    public const string KindTemplate = "template";
    public const string KindPrompt = "prompt";
    public const string KindInquirySource = "lead";
    public const string KindDeal = "deal";
    public const string KindCriterion = "criterion";
    public const string KindPrice = "price";

    public const string KindProduct = "product";
    internal static readonly string[] Kinds = { KindActivity, KindTemplate, KindPrompt, KindInquirySource, KindDeal, KindCriterion, KindPrice, KindProduct };

    public const string OpUpsert = "upsert";
    public const string OpArchive = "archive";

    private static readonly HashSet<string> Forbidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "id", "key", "archived" };
    private static readonly HashSet<string> ForbiddenOnProduct = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "priceTiers", "productCSSFileName", "productCSSFileContent", "logo", "refLogo" };

    internal static string DefaultTextField(string kind) => kind switch
    {
        KindActivity => "description",
        KindTemplate => "body",
        KindPrompt => "prompt",
        _ => null,
    };

    internal const string MessageFormat =
@"OUTPUT FORMAT - STRICT. Follow this exactly.

Your answer has two parts, in this order.

PART 1 - ALWAYS. A message for the person:

@@@MESSAGE
<Markdown, in the language of the person's message>
@@@END

";

    internal const string RecordFormat =
@"Each record block is

@@@RECORD
{""op"": ""upsert"", ""kind"": ""activity"", ""id"": ""<id from the CONFIGURATION RECORDS list>"", ""reason"": ""<one sentence: why>"", ""fields"": {""name"": ""..."", ""daysOffset"": 3}}
@@@END

optionally followed by body blocks for the same record:

@@@TEXT <field>
<the whole new body, raw HTML or text, no escaping>
@@@END

@@@EDIT op=replace field=<field>
@@@FIND
<a snippet copied VERBATIM from the current body, unique in it>
@@@WITH
<the new text>
@@@END

Records:
- ""kind"": activity (a step / activity template), template (a document template), prompt, lead (a lead setting),
  deal (a deal setting), criterion (a stage criterion), price (a price tier of a product, with its priceItems), product (an edition of the family:
  name, parentProductKey, currency - never its price list, stylesheet or logos). Only the product at the top of the
  family (no parentProductKey) carries ""otherProcessProduct"": what a product of ANOTHER process becomes when it is
  added to a deal of this one, LINKED_DEAL (a deal of its own, linked to this one) or ITEM (an item of this deal).
- A step (activity) has a ""stepKey"": steps of two processes with the same stepKey are the SAME step. A deal that sells a
  product of another process as an item gets the entry steps of that product for its stage (and again for every later
  stage), apart from those whose stepKey already runs or ran on the deal, so the customer does not get two demos. Lower
  case, no accents, words joined by a hyphen (""demo-of-the-product""). A step without one uses the key made of its
  name; set it only to make two steps with different names one step, or two steps with one name different steps.
- A stage criterion (criterion) is one thing the rep must find out while the deal is in a stage: ""name"" (what we need to
  know), ""question"" (how to ask for it in the call script), ""dealStage"" (an open stage, 1SCREENING to 6CONTRACT), ""required""
  (moving the deal on without it warns the rep, it never blocks), ""order"" and ""productKey"". A sub-product inherits the criteria
  of its parents. ""criterionKey"" says which criteria are the SAME one: a sub-product's criterion replaces its parent's with
  that key, and a deal that sells products of two processes asks for it once. Without it the key is made of the name.
- ""op"": ""upsert"" changes a record or creates one; ""archive"" retires one (no fields).
- An existing record is named by ""id"" from the CONFIGURATION RECORDS list. A NEW record has no id but a ""key"" you
  make up (""new-offer-email""); other records of THIS answer refer to it by that key (e.g. ""inputPromptKey"").
  A new price tier also names its ""product"" (a product id from the list, or the key of a new product).
- ""fields"" holds only what changes, with the field names of the record as read_record returns them. A field set
  to null is cleared. A list replaces the list, except priceItems, which are matched by their ""key"" (a new item has
  a new key). ""activityResultConfig"" (the rules of a step) replaces all rules; leave it out to keep them.
- A document is filled and followed by the settings of its TEMPLATE, not of a step: ""fillPromptKey"", ""briefPromptKey"" (writes the
  brief first), ""fillInput"" (DEAL_EVIDENCE, PREVIOUS_OUTPUT, ATTACHMENTS) and ""documentRules"": a list of { ""documentStatus"":
  CONFIRMED or SIGNED, ""moveToNextStage"", ""nextActivitiesKeys"", ""nextTemplatesKeys"" } that replaces all rules of the template. The
  e-mail that takes the document to the customer follows CONFIRMED.
- The offer of a deal that sells MORE THAN ONE PRODUCT stays one document: the template of the deal's main product takes in a
  section for each other product the deal sells, at its element marked data-product-sections (an empty element; without such
  a product it leaves nothing behind). A section is a document template of that other product with ""productSection"": true:
  its price blocks (data-price-block) list the prices of its own product only, and {{section_product}} prints the product's
  name. A section is never created as a document of its own, so no rule names it in ""nextTemplatesKeys"".
- A document is CREATED by a rule, never by a step: a rule of a step (an item of ""activityResultConfig"") names the document
  templates to create in ""nextTemplatesKeys"", next to its next steps in ""defaultActivitiesKeys""; each appears on the deal as a
  draft the rep confirms. A rule that leaves ""nextTemplatesKeys"" out keeps the documents it had; [] removes them. Never create
  a step of the type Document or with ""stepOperation"": DOCUMENT_FILL, and never set ""documentTemplateKey"" on a step.
- ""defaultActivityState"" is never AI: the application sets AI by itself while it prepares an activity.
- Bodies (activity description, template body, prompt text) go in @@@TEXT or @@@EDIT, never inside ""fields"".
  Prefer @@@EDIT for a small change of a long body; read the record with read_record first, because a FIND
  snippet that is not verbatim and unique makes the whole record invalid. <field> defaults to the body of the kind.
";

    internal const string MarkerRule =
@"
Every marker line (@@@MESSAGE, @@@RECORD, @@@TEXT, @@@EDIT, @@@FIND, @@@WITH, @@@END) stands alone on its own line,
starting at the beginning of the line. Write nothing outside these blocks: no preamble, no code fences.";

    internal const string Instructions = MessageFormat
        + "PART 2 - ONLY when the person asks to CHANGE the configuration: zero or more record blocks.\n\n"
        + RecordFormat
        + @"- At most 12 records. Change only what the person asked for; deals and activities that already exist are never
  changed - only templates and settings.
- When the request is unclear, ask in the message and write no record.
"
        + MarkerRule;

    public sealed class Reply
    {
        public string Message = "";
        public List<Op> Ops = new List<Op>();

        public List<string> Rejected = new List<string>();
        public bool Truncated;
    }

    public sealed class Op
    {
        public int Index;
        public string Kind;
        public string Action = OpUpsert;
        public string Id;
        public string Key;

        public string Product;
        public string Reason;
        public JsonObject Fields = new JsonObject();

        public Dictionary<string, string> Texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, StringBuilder> Edits = new Dictionary<string, StringBuilder>(StringComparer.OrdinalIgnoreCase);
        public string Ref => Id ?? Key;
        public override string ToString() => $"{Index}: {Action} {Kind} {Ref}";
    }

    public static Reply Parse(string raw, int maxRecords = MaxRecords)
    {
        try { return ParseCore(raw, maxRecords); }
        catch (Exception ex)
        {
            App.Log.Warning($"ConfigChangeSet.Parse: {ex.GetType().Name}: {ex.Message}");
            return new Reply { Message = (raw ?? "").Trim() };
        }
    }

    private static Reply ParseCore(string raw, int maxRecords)
    {
        var reply = new Reply();
        var text = (HtmlUtils.StripCodeFences(raw ?? "") ?? "").ReplaceLineEndings("\n");
        var lines = text.Split('\n');
        if (!lines.Any(l => IsMarker(l, AssistantProtocol.MessageMarker)))
        {
            reply.Message = text.Trim();
            return reply;
        }

        Op current = null;
        var index = 0;
        var i = 0;
        string Body(out bool closed)
        {

            var sb = new List<string>();
            closed = false;
            while (i < lines.Length)
            {
                if (IsMarker(lines[i], AssistantProtocol.EndMarker)) { closed = true; i++; break; }
                sb.Add(lines[i]);
                i++;
            }
            return string.Join("\n", sb);
        }

        while (i < lines.Length)
        {
            var line = lines[i].Trim();
            if (IsMarker(line, AssistantProtocol.MessageMarker))
            {
                i++;

                var sb = new List<string>();
                while (i < lines.Length && !IsMarker(lines[i], AssistantProtocol.EndMarker) && !IsMarker(lines[i], RecordMarker))
                    sb.Add(lines[i++]);
                if (i < lines.Length && IsMarker(lines[i], AssistantProtocol.EndMarker)) i++;
                reply.Message = string.Join("\n", sb).Trim();
                continue;
            }
            if (IsMarker(line, RecordMarker))
            {
                i++;
                var json = Body(out var closed);
                if (!closed) { reply.Truncated = true; current = null; break; }
                index++;
                if (index > maxRecords)
                {
                    reply.Rejected.Add($"Record {index}: more than {maxRecords} records in one answer - not done.");
                    current = null;
                    continue;
                }
                current = ParseRecord(json, index, out var error);
                if (current == null) reply.Rejected.Add($"Record {index}: {error}");
                else reply.Ops.Add(current);
                continue;
            }
            if (line.StartsWith(TextMarker, StringComparison.Ordinal))
            {
                var field = line.Substring(TextMarker.Length).Trim();
                i++;
                var body = Body(out var closed);
                if (!closed) { reply.Truncated = true; DropTruncated(reply, current); break; }
                if (current == null) { reply.Rejected.Add("A text block without a record before it - ignored."); continue; }
                field = field.Length == 0 ? DefaultTextField(current.Kind) : field;
                if (field == null) { reply.Rejected.Add($"Record {current.Index}: a text block names no field."); continue; }
                current.Texts[field] = body.Trim('\n');
                continue;
            }
            if (line.StartsWith(EditMarker, StringComparison.Ordinal))
            {
                var (op, field) = EditHeader(line.Substring(EditMarker.Length));
                i++;
                var find = new List<string>(); var with = new List<string>();
                List<string> into = null;
                var closed = false;
                while (i < lines.Length)
                {
                    if (IsMarker(lines[i], "@@@FIND")) { into = find; i++; continue; }
                    if (IsMarker(lines[i], "@@@WITH")) { into = with; i++; continue; }
                    if (IsMarker(lines[i], AssistantProtocol.EndMarker)) { closed = true; i++; break; }
                    into?.Add(lines[i]);
                    i++;
                }
                if (!closed) { reply.Truncated = true; DropTruncated(reply, current); break; }
                if (current == null) { reply.Rejected.Add("An edit block without a record before it - ignored."); continue; }
                field ??= DefaultTextField(current.Kind);
                if (field == null) { reply.Rejected.Add($"Record {current.Index}: an edit block names no field."); continue; }
                if (!current.Edits.TryGetValue(field, out var sbEdits)) current.Edits[field] = sbEdits = new StringBuilder();
                sbEdits.Append("@@@EDIT op=").Append(op).Append('\n')
                    .Append("@@@FIND\n").Append(string.Join("\n", find)).Append('\n')
                    .Append("@@@WITH\n").Append(string.Join("\n", with)).Append('\n')
                    .Append("@@@END\n");
                continue;
            }
            i++;
        }
        return reply;
    }

    public static List<Op> ParseRecords(string changes) =>
        Parse(AssistantProtocol.MessageMarker + "\n" + AssistantProtocol.EndMarker + "\n" + (changes ?? ""), int.MaxValue).Ops;

    private static void DropTruncated(Reply reply, Op current)
    {
        if (current == null) return;
        reply.Ops.Remove(current);
        reply.Rejected.Add($"Record {current.Index}: its body was cut off - not done.");
    }

    private static bool IsMarker(string line, string marker) => (line ?? "").Trim() == marker;

    private static (string Op, string Field) EditHeader(string rest)
    {
        string op = "replace", field = null;
        foreach (var token in (rest ?? "").Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = token.IndexOf('=');
            if (eq < 0) { op = token; continue; }
            var name = token.Substring(0, eq).Trim().ToLowerInvariant();
            var value = token.Substring(eq + 1).Trim();
            if (name == "op" && value.Length > 0) op = value;
            else if (name == "field" && value.Length > 0) field = value;
        }
        return (op, field);
    }

    internal static Op ParseRecord(string json, int index, out string error)
    {
        error = null;
        JsonNode node;
        try { node = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }); }
        catch (JsonException ex) { error = $"not valid JSON ({ex.Message})."; return null; }
        if (node is not JsonObject o) { error = "the record is not a JSON object."; return null; }

        string Str(string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
        var op = new Op
        {
            Index = index,
            Kind = (Str("kind") ?? "").ToLowerInvariant(),
            Action = (Str("op") ?? OpUpsert).ToLowerInvariant(),
            Id = Str("id"),
            Key = Str("key"),
            Product = Str("product"),
            Reason = Str("reason"),
        };
        if (Array.IndexOf(Kinds, op.Kind) < 0) { error = $"unknown kind '{op.Kind}' (activity, template, prompt, lead, deal, criterion, price, product)."; return null; }
        if (op.Action != OpUpsert && op.Action != OpArchive) { error = $"unknown op '{op.Action}' (upsert, archive)."; return null; }
        if (op.Ref == null) { error = "the record names neither an id nor a key."; return null; }
        if (o["fields"] is JsonObject fields) op.Fields = (JsonObject)fields.DeepClone();
        else if (o["fields"] != null) { error = "\"fields\" is not an object."; return null; }
        return op;
    }

    private static readonly JsonSerializerOptions DtoJson = new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static JsonObject ToNode<T>(T dto) => JsonSerializer.SerializeToNode(dto, DtoJson) as JsonObject ?? new JsonObject();
    internal static T FromNode<T>(JsonObject node) => node.Deserialize<T>(DtoJson);
    internal static string ToJson<T>(T dto) => JsonSerializer.Serialize(dto, DtoJson);

    public static SettingsExportDto BaseExport(AppDatabase db, Product root)
    {
        if (root == null) return null;
        var export = YamlExportUtils.BuildExportForProduct(db, root.Id);
        if (export == null) return null;
        var family = ConfigurationVersions.Family(db, root).Select(p => p.Id).ToHashSet();
        var have = export.PromptSettings.Select(p => p.Id).Where(id => id.HasValue).Select(id => id.Value).ToHashSet();
        foreach (var p in db.PromptSettingSet.ToList().Where(p => p.Product != null && family.Contains(p.Product.Id) && !have.Contains(p.Id)))
        {
            var model = AiService.SafeAiModel(p);
            export.PromptSettings.Add(new PromptSettingDto
            {
                Key = p.Id.ToString(),
                Id = p.Id,
                Name = p.Name,
                AiModelKey = YamlExportUtils.AiModelKeyOf(model),
                DefaultPromptFor = p.DefaultPromptFor == null || p.DefaultPromptFor.Code == "NONE" ? null : p.DefaultPromptFor.Code,
                Prompt = p.Prompt,
                Archived = p.Archived,
                ProductKey = p.Product.Id.ToString(),
            });
            if (model != null && !export.AiModels.Any(m => m.Id == model.Id))
                export.AiModels.Add(YamlExportUtils.ToAiModelDto(model));
        }

        foreach (var model in db.AIModelSet.ToList().Where(x => !export.AiModels.Any(m => m.Id == x.Id)))
            export.AiModels.Add(YamlExportUtils.ToAiModelDto(model));
        return export;
    }

    internal static SettingsExportDto Clone(SettingsExportDto dto) => JsonSerializer.Deserialize<SettingsExportDto>(JsonSerializer.Serialize(dto, DtoJson), DtoJson);

    public sealed class Outcome
    {
        public Op Op;
        public bool Ok;
        public string Error;
        public string Name;
        public bool IsNew;
    }

    public sealed class MergeResult
    {
        public SettingsExportDto Merged;
        public List<Outcome> Outcomes = new List<Outcome>();
        public IEnumerable<Outcome> Refused => Outcomes.Where(o => !o.Ok);
        public IEnumerable<Outcome> Applied => Outcomes.Where(o => o.Ok);
    }

    public static MergeResult Merge(SettingsExportDto baseExport, IEnumerable<Op> ops, string defaultProductKey)
    {
        var result = new MergeResult { Merged = Clone(baseExport) };
        var m = result.Merged;

        string InFamily(string productKey) => productKey == null || m.Products.Any(p => string.Equals(p.Key, productKey, StringComparison.OrdinalIgnoreCase))
            ? null : $"productKey '{productKey}' is not a product of this family.";
        foreach (var op in ops ?? Enumerable.Empty<Op>())
        {
            var outcome = new Outcome { Op = op };
            try
            {
                switch (op.Kind)
                {
                    case KindProduct:
                        {
                            if (op.Action == OpArchive) { outcome.Error = App.Translations.Configuration.ProductArchivedThroughProposal; break; }
                            var root = m.Products.FirstOrDefault(p => p.ParentProductKey == null) ?? m.Products.FirstOrDefault();
                            Apply(m.Products, op, outcome, p => p.Key, p => p.Name,
                                k => new ProductSettingsDto
                                {
                                    Key = k,
                                    ParentProductKey = root?.Key,
                                    Currency = root?.Currency,
                                    DeliveryApp = root?.DeliveryApp,
                                    Tenant = root?.Tenant,
                                    ProductCSSFileName = root?.ProductCSSFileName,
                                    ProductCSSFileContent = root?.ProductCSSFileContent,
                                },
                                p => p.ParentProductKey == null
                                    ? (root != null && !string.Equals(p.Key, root.Key, StringComparison.OrdinalIgnoreCase) ? "a new product belongs under a product of this family (parentProductKey)." : null)
                                    : string.Equals(p.ParentProductKey, p.Key, StringComparison.OrdinalIgnoreCase) ? "a product cannot be its own parent." : InFamily(p.ParentProductKey));
                            break;
                        }
                    case KindActivity:
                        {
                            var was = m.DefaultActivities.FirstOrDefault(d => KeyMatches(d.Key, d.Id, op));
                            Apply(m.DefaultActivities, op, outcome, d => d.Key, d => d.Name, k => new DefaultActivitySettingsDto { Key = k, ProductKey = defaultProductKey },
                                a => string.Equals(a.DefaultActivityState, "AI", StringComparison.OrdinalIgnoreCase)
                                    ? "the state AI is set by the application while the AI prepares an activity; a template never starts in it."
                                    : BecomesDocumentStep(was, a)
                                        ? "a step never creates a document: name the document template in \"nextTemplatesKeys\" of the rule that should create it."
                                        : InFamily(a.ProductKey));
                            if (outcome.Ok)
                            {

                                foreach (var a in m.DefaultActivities)
                                    foreach (var rule in a.ActivityResultConfig ?? new List<ActivityResultConfigDto>())
                                        if (string.IsNullOrEmpty(rule.DefaultActivityKey))
                                            rule.DefaultActivityKey = a.Key;
                                KeepRuleDocuments(was, m.DefaultActivities.FirstOrDefault(d => KeyMatches(d.Key, d.Id, op)));
                            }
                            break;
                        }
                    case KindTemplate: Apply(m.DocumentTemplates, op, outcome, d => d.Key, d => d.Name, k => new DocumentTemplateDto { Key = k, ProductKey = defaultProductKey }, t => InFamily(t.ProductKey)); break;
                    case KindPrompt: Apply(m.PromptSettings, op, outcome, d => d.Key, d => d.Name, k => new PromptSettingDto { Key = k, ProductKey = defaultProductKey }, p => InFamily(p.ProductKey)); break;
                    case KindInquirySource: Apply(m.LeadSettings, op, outcome, d => d.Key, d => d.Name, k => new InquirySourceDto { Key = k, ProductKey = defaultProductKey }, l => InFamily(l.ProductKey)); break;
                    case KindDeal: Apply(m.DealSettings, op, outcome, d => d.Key, d => d.Name, k => new DealSettingDto { Key = k, ProductKey = defaultProductKey }, d => InFamily(d.ProductKey)); break;
                    case KindCriterion:
                        m.StageCriteria ??= new List<StageCriterionDto>();
                        Apply(m.StageCriteria, op, outcome, d => d.Key, d => d.Name, k => new StageCriterionDto { Key = k, ProductKey = defaultProductKey },
                            c => !StageCriteria.IsOpenPipelineStage(DealStage.AllEntries.FirstOrDefault(s => s.Code == c.DealStage))
                                ? $"dealStage '{c.DealStage}' is not an open stage (1SCREENING to 6CONTRACT)."
                                : c.ProductKey == null ? "a stage criterion belongs to a product (productKey)." : InFamily(c.ProductKey));
                        break;
                    case KindPrice: ApplyPrice(m, op, outcome, defaultProductKey); break;
                }
            }
            catch (Exception ex)
            {
                outcome.Ok = false;
                outcome.Error = $"{ex.GetType().Name}: {ex.Message}";
            }
            result.Outcomes.Add(outcome);
        }
        return result;
    }

    internal static bool BecomesDocumentStep(DefaultActivitySettingsDto was, DefaultActivitySettingsDto now) =>
        IsDocumentStep(now) && now.Archived != true && !IsDocumentStep(was);

    private static bool IsDocumentStep(DefaultActivitySettingsDto a) =>
        a != null && (string.Equals(a.StepOperation, "DOCUMENT_FILL", StringComparison.OrdinalIgnoreCase)
            || string.Equals(a.Type, "Document", StringComparison.OrdinalIgnoreCase));

    internal static void KeepRuleDocuments(DefaultActivitySettingsDto was, DefaultActivitySettingsDto now)
    {
        if (was?.ActivityResultConfig == null || now?.ActivityResultConfig == null || ReferenceEquals(was, now))
            return;
        foreach (var rule in now.ActivityResultConfig.Where(r => r != null && r.NextTemplatesKeys == null))
        {
            var previous = was.ActivityResultConfig.FirstOrDefault(r => r?.NextTemplatesKeys != null
                && string.Equals(r.ActivityState, rule.ActivityState, StringComparison.OrdinalIgnoreCase));
            if (previous != null)
                rule.NextTemplatesKeys = previous.NextTemplatesKeys.ToList();
        }
    }

    private static bool KeyMatches(string key, Guid? id, Op op) =>
        (op.Id != null && (string.Equals(key, op.Id, StringComparison.OrdinalIgnoreCase) || (id.HasValue && string.Equals(id.Value.ToString(), op.Id, StringComparison.OrdinalIgnoreCase))))
        || (op.Id == null && op.Key != null && string.Equals(key, op.Key, StringComparison.Ordinal));

    private static void Apply<T>(List<T> list, Op op, Outcome outcome, Func<T, string> keyOf, Func<T, string> nameOf, Func<string, T> create,
        Func<T, string> check) where T : class
    {
        var idProp = typeof(T).GetProperty("Id");
        Guid? IdOf(T x) => idProp?.GetValue(x) as Guid?;
        var index = list.FindIndex(x => KeyMatches(keyOf(x), IdOf(x), op));
        if (index < 0 && op.Id != null)
        {
            outcome.Error = Texts.Format(App.Translations.Configuration.IdProductFamily, op.Kind, op.Id);
            return;
        }
        if (op.Action == OpArchive)
        {
            if (index < 0) { outcome.Error = Texts.Format(App.Translations.Configuration.Archive, op.Kind, op.Ref); return; }
            var node = ToNode(list[index]);
            node["archived"] = true;
            list[index] = FromNode<T>(node);
            outcome.Ok = true;
            outcome.Name = nameOf(list[index]);
            return;
        }

        var isNew = index < 0;
        var record = isNew ? create(op.Key) : list[index];
        var merged = Overlay(record, op, out var error);
        if (merged == null) { outcome.Error = error; return; }
        if (string.IsNullOrWhiteSpace(nameOf(merged))) { outcome.Error = App.Translations.Configuration.NewRecordNeedsName; return; }
        var refusal = check(merged);
        if (refusal != null) { outcome.Error = refusal; return; }
        if (isNew) list.Add(merged); else list[index] = merged;
        outcome.Ok = true;
        outcome.IsNew = isNew;
        outcome.Name = nameOf(merged);
    }

    private static void ApplyPrice(SettingsExportDto m, Op op, Outcome outcome, string defaultProductKey)
    {
        ProductSettingsDto owner = null;
        var index = -1;
        foreach (var p in m.Products)
        {
            index = p.PriceTiers.FindIndex(t => KeyMatches(t.Key, null, op));
            if (index >= 0) { owner = p; break; }
        }
        if (owner == null && op.Id != null) { outcome.Error = Texts.Format(App.Translations.Configuration.PriceTierIdProductFamily, op.Id); return; }
        if (op.Action == OpArchive)
        {
            if (owner == null) { outcome.Error = Texts.Format(App.Translations.Configuration.PriceTierArchive, op.Ref); return; }
            owner.PriceTiers[index].Archived = true;
            outcome.Ok = true;
            outcome.Name = owner.PriceTiers[index].Name;
            return;
        }
        var isNew = owner == null;
        if (isNew)
        {
            var productKey = op.Product ?? defaultProductKey;
            owner = m.Products.FirstOrDefault(p => string.Equals(p.Key, productKey, StringComparison.OrdinalIgnoreCase));
            if (owner == null) { outcome.Error = Texts.Format(App.Translations.Configuration.ProductProductFamily, productKey); return; }
        }
        var tier = isNew ? new PriceTierDto { Key = op.Key } : owner.PriceTiers[index];
        var merged = Overlay(tier, op, out var error);
        if (merged == null) { outcome.Error = error; return; }
        if (string.IsNullOrWhiteSpace(merged.Name)) { outcome.Error = App.Translations.Configuration.NewPriceTierNeedsName; return; }
        if (isNew) owner.PriceTiers.Add(merged); else owner.PriceTiers[index] = merged;
        outcome.Ok = true;
        outcome.IsNew = isNew;
        outcome.Name = merged.Name;
    }

    internal static T Overlay<T>(T record, Op op, out string error) where T : class
    {
        error = null;
        var node = ToNode(record);
        var allowed = typeof(T).GetProperties().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string Canonical(string name) => allowed.FirstOrDefault(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

        foreach (var (name, value) in op.Fields.ToList())
        {
            if (Forbidden.Contains(name)) { error = $"the field '{name}' cannot be set (use op archive to retire a record)."; return null; }
            if (op.Kind == KindProduct && ForbiddenOnProduct.Contains(name)) { error = $"the field '{name}' of a product is not written by a proposal (the price list is a price record)."; return null; }
            var field = Canonical(name);
            if (field == null) { error = $"a {op.Kind} has no field '{name}'."; return null; }
            MergeInto(node, field, value);
        }
        foreach (var (name, text) in op.Texts)
        {
            var field = Canonical(name);
            if (field == null) { error = $"a {op.Kind} has no field '{name}' for the text block."; return null; }
            node[field] = text;
        }
        foreach (var (name, blocks) in op.Edits)
        {
            var field = Canonical(name);
            if (field == null) { error = $"a {op.Kind} has no field '{name}' for the edit blocks."; return null; }
            var current = node[field] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
            if (string.IsNullOrEmpty(current)) { error = $"the field '{field}' is empty - write it with @@@TEXT, there is nothing to edit."; return null; }
            var edited = AiService.ApplyEditBlocks(current, blocks.ToString(), out var unresolved);
            if (unresolved > 0) { error = $"{unresolved} edit block(s) of '{field}' did not match the current text verbatim and uniquely."; return null; }
            node[field] = edited;
        }
        try { return FromNode<T>(node); }
        catch (JsonException ex) { error = $"a field has the wrong type ({ex.Message})."; return null; }
    }

    private static void MergeInto(JsonObject target, string field, JsonNode value)
    {
        if (value is JsonArray incoming && target[field] is JsonArray existing
            && incoming.All(x => x is JsonObject o && o["key"] != null) && existing.All(x => x is JsonObject))
        {
            var merged = new JsonArray();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var old in existing.OfType<JsonObject>())
            {
                var key = old["key"]?.ToString();
                var match = key == null ? null : incoming.OfType<JsonObject>().FirstOrDefault(n => string.Equals(n["key"]?.ToString(), key, StringComparison.OrdinalIgnoreCase));
                var copy = (JsonObject)old.DeepClone();
                if (match != null)
                {
                    used.Add(key);
                    foreach (var (k, v) in match.ToList()) copy[k] = v?.DeepClone();
                }
                merged.Add(copy);
            }
            foreach (var n in incoming.OfType<JsonObject>().Where(n => !used.Contains(n["key"]!.ToString())))
                merged.Add(n.DeepClone());
            target[field] = merged;
            return;
        }
        target[field] = value?.DeepClone();
    }

    public sealed class FieldChange
    {
        public string Field;
        public string Before;
        public string After;
    }

    public sealed class RecordChange
    {
        public string Kind;
        public string Key;
        public string Name;
        public string What;
        public List<FieldChange> Fields = new List<FieldChange>();
    }

    public static List<RecordChange> Compare(SettingsExportDto before, SettingsExportDto after)
    {
        var changes = new List<RecordChange>();
        void Each<T>(string kind, IEnumerable<T> a, IEnumerable<T> b, Func<T, string> key, Func<T, string> name)
        {
            var old = (a ?? Enumerable.Empty<T>()).Where(x => key(x) != null).GroupBy(key).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            foreach (var x in b ?? Enumerable.Empty<T>())
            {
                var k = key(x);
                if (k == null) continue;
                var now = ToNode(x);
                if (!old.TryGetValue(k, out var prev))
                {
                    changes.Add(new RecordChange { Kind = kind, Key = k, Name = name(x), What = "new", Fields = FieldsOf(new JsonObject(), now) });
                    continue;
                }
                var was = ToNode(prev);
                if (JsonNode.DeepEquals(was, now)) continue;
                var archived = now["archived"]?.GetValue<bool>() == true && was["archived"]?.GetValue<bool>() != true;
                changes.Add(new RecordChange { Kind = kind, Key = k, Name = name(x), What = archived ? "archived" : "changed", Fields = FieldsOf(was, now) });
            }
        }
        Each(KindActivity, before.DefaultActivities, after.DefaultActivities, x => x.Key, x => x.Name);
        Each(KindTemplate, before.DocumentTemplates, after.DocumentTemplates, x => x.Key, x => x.Name);
        Each(KindPrompt, before.PromptSettings, after.PromptSettings, x => x.Key, x => x.Name);
        Each(KindInquirySource, before.LeadSettings, after.LeadSettings, x => x.Key, x => x.Name);
        Each(KindDeal, before.DealSettings, after.DealSettings, x => x.Key, x => x.Name);
        Each(KindCriterion, before.StageCriteria, after.StageCriteria, x => x.Key, x => x.Name);
        Each(KindPrice, before.Products.SelectMany(p => p.PriceTiers), after.Products.SelectMany(p => p.PriceTiers), x => x.Key, x => x.Name);

        ProductSettingsDto Header(ProductSettingsDto p) => new ProductSettingsDto
        { Key = p.Key, Id = p.Id, Name = p.Name, ParentProductKey = p.ParentProductKey, Currency = p.Currency, DealSummaryPromptKey = p.DealSummaryPromptKey, DeliveryApp = p.DeliveryApp, Tenant = p.Tenant, ErpTarget = p.ErpTarget, OtherProcessProduct = p.OtherProcessProduct, PriceTiers = null };
        Each(KindProduct, before.Products.Select(Header), after.Products.Select(Header), x => x.Key, x => x.Name);
        return changes;
    }

    private static List<FieldChange> FieldsOf(JsonObject was, JsonObject now)
    {
        var list = new List<FieldChange>();
        foreach (var name in was.Select(p => p.Key).Union(now.Select(p => p.Key)).Distinct())
        {
            if (name == "id" || name == "key") continue;
            var a = was[name];
            var b = now[name];
            if (JsonNode.DeepEquals(a, b)) continue;
            list.Add(new FieldChange { Field = name, Before = Show(a), After = Show(b) });
        }
        return list;
    }

    private static string Show(JsonNode n) => n == null ? null : n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n.ToJsonString(DtoJson);

    public static string RecordsOutline(SettingsExportDto export)
    {
        if (export == null) return "## CONFIGURATION RECORDS\n(none)\n";
        var sb = new StringBuilder("## CONFIGURATION RECORDS (id = the record's id for @@@RECORD and read_record)\n");
        string NameOf<T>(IEnumerable<T> items, Func<T, string> key, Func<T, string> name, string k) =>
            k == null ? null : items.Where(i => string.Equals(key(i), k, StringComparison.OrdinalIgnoreCase)).Select(name).FirstOrDefault() ?? k;
        string Prompt(string k) => NameOf(export.PromptSettings, x => x.Key, x => x.Name, k);
        string Act(string k) => NameOf(export.DefaultActivities, x => x.Key, x => x.Name, k);

        sb.Append("### Products and price tiers\n");
        foreach (var p in export.Products)
        {
            sb.Append("- product ").Append(p.Key).Append(" ").Append(p.Name).Append(p.ParentProductKey != null ? $" (under {NameOf(export.Products, x => x.Key, x => x.Name, p.ParentProductKey)})" : "").Append('\n');
            foreach (var t in p.PriceTiers.Where(t => t.Archived != true))
                sb.Append("  - price ").Append(t.Key).Append(" ").Append(t.Name).Append(": ").Append(t.PriceItems.Count).Append(" item(s)\n");
        }
        sb.Append("### Activity templates (steps)\n");
        foreach (var a in export.DefaultActivities.Where(a => a.Archived != true))
        {
            sb.Append("- activity ").Append(a.Key).Append(" ").Append(a.Name).Append(" [").Append(a.Type);
            if (!string.IsNullOrEmpty(a.StepOperation)) sb.Append(", ").Append(a.StepOperation);
            if (!string.IsNullOrEmpty(a.DefaultActivityState)) sb.Append(", starts ").Append(a.DefaultActivityState);
            sb.Append(']');
            if (a.InputPromptKey != null) sb.Append(" input prompt: ").Append(Prompt(a.InputPromptKey));
            if (a.OutputPromptKey != null) sb.Append(" output prompt: ").Append(Prompt(a.OutputPromptKey));
            if (a.DocumentTemplateKey != null) sb.Append(" document: ").Append(NameOf(export.DocumentTemplates, x => x.Key, x => x.Name, a.DocumentTemplateKey));

            var stepKey = StepKeys.Normalize(a.StepKey);
            if (stepKey.Length == 0) stepKey = StepKeys.FromName(a.Name);
            if (stepKey.Length > 0) sb.Append(" step key: ").Append(stepKey);
            sb.Append(" (description ").Append((a.Description ?? "").Length).Append(" chars)\n");
            foreach (var r in a.ActivityResultConfig ?? new List<ActivityResultConfigDto>())
                sb.Append("  - when ").Append(r.ActivityState).Append(": stage ").Append(r.MoveToNextStage ?? "-").Append(", next ")
                  .Append(string.Join(", ", (r.DefaultActivitiesKeys ?? new List<string>()).Select(Act)
                      .Concat((r.NextTemplatesKeys ?? new List<string>()).Select(k => "document " + NameOf(export.DocumentTemplates, x => x.Key, x => x.Name, k))))).Append('\n');
        }
        sb.Append("### Prompts\n");
        foreach (var p in export.PromptSettings.Where(p => p.Archived != true))
            sb.Append("- prompt ").Append(p.Key).Append(" ").Append(p.Name).Append(p.DefaultPromptFor != null ? $" [role {p.DefaultPromptFor}]" : "")
              .Append(p.ProductKey == null ? " (shared)" : "").Append(" (").Append((p.Prompt ?? "").Length).Append(" chars)\n");
        sb.Append("### Document templates\n");
        foreach (var t in export.DocumentTemplates.Where(t => t.Archived != true))
            sb.Append("- template ").Append(t.Key).Append(" ").Append(t.Name).Append(" [").Append(t.DocumentType).Append(']')
              .Append(t.ProductKey == null ? " (shared by every product)" : "")
              .Append(t.ProductSection == true ? " (section of an offer)" : "")
              .Append(t.FillPromptKey != null ? " fill prompt: " + Prompt(t.FillPromptKey) : "").Append(t.BriefPromptKey != null ? " brief prompt: " + Prompt(t.BriefPromptKey) : "")
              .Append(" (").Append((t.Body ?? "").Length).Append(" chars)\n")
              .Append(string.Concat((t.DocumentRules ?? new List<DocumentRuleDto>()).Select(r => $"  - when {r.DocumentStatus}: stage {r.MoveToNextStage ?? "-"}, next "
                  + string.Join(", ", (r.NextActivitiesKeys ?? new List<string>()).Select(Act)
                      .Concat((r.NextTemplatesKeys ?? new List<string>()).Select(k => "document " + NameOf(export.DocumentTemplates, x => x.Key, x => x.Name, k)))) + "\n")));
        sb.Append("### Entry points\n");
        foreach (var l in export.LeadSettings.Where(l => l.Archived != true))
            sb.Append("- lead ").Append(l.Key).Append(" ").Append(l.Name).Append(": ").Append(string.Join(", ", (l.DefaultActivitiesKeys ?? new List<string>()).Select(Act))).Append('\n');
        foreach (var d in export.DealSettings.Where(d => d.Archived != true))
            sb.Append("- deal ").Append(d.Key).Append(" ").Append(d.Name).Append(" (stage ").Append(d.DealStage).Append("): ").Append(Act(d.DefaultActivityKey)).Append('\n');
        sb.Append(StageCriteria.CriteriaOutlineSection(export.StageCriteria, k => NameOf(export.Products, x => x.Key, x => x.Name, k)));
        if (export.AiModels.Count > 0)
        {
            sb.Append("### AI models (aiModelKey of a prompt)\n");
            foreach (var m in export.AiModels)
                sb.Append("- ").Append(m.Key).Append(' ').Append(m.Name).Append(" (").Append(m.Model).Append(")\n");
        }
        if (export.EnumOptions != null && export.EnumOptions.Count > 0)
        {
            sb.Append("### Allowed values\n");
            foreach (var (k, v) in export.EnumOptions)
                sb.Append("- ").Append(k).Append(": ").Append(string.Join(", ", v)).Append('\n');
        }
        return sb.ToString();
    }

    public static object ReadRecord(SettingsExportDto export, string id, out string kind)
    {
        kind = null;
        if (export == null || string.IsNullOrWhiteSpace(id)) return null;
        bool Is(string key, Guid? gid) => string.Equals(key, id, StringComparison.OrdinalIgnoreCase) || (gid.HasValue && string.Equals(gid.Value.ToString(), id, StringComparison.OrdinalIgnoreCase));
        object found;
        if ((found = export.DefaultActivities.FirstOrDefault(x => Is(x.Key, x.Id))) != null) { kind = KindActivity; return found; }
        if ((found = export.DocumentTemplates.FirstOrDefault(x => Is(x.Key, x.Id))) != null) { kind = KindTemplate; return found; }
        if ((found = export.PromptSettings.FirstOrDefault(x => Is(x.Key, x.Id))) != null) { kind = KindPrompt; return found; }
        if ((found = export.LeadSettings.FirstOrDefault(x => Is(x.Key, x.Id))) != null) { kind = KindInquirySource; return found; }
        if ((found = export.DealSettings.FirstOrDefault(x => Is(x.Key, x.Id))) != null) { kind = KindDeal; return found; }
        if ((found = export.StageCriteria?.FirstOrDefault(x => Is(x.Key, x.Id))) != null) { kind = KindCriterion; return found; }
        foreach (var p in export.Products)
        {
            if (Is(p.Key, p.Id)) { kind = "product"; return new { p.Key, p.Name, p.ParentProductKey, p.Currency, p.DealSummaryPromptKey, p.OtherProcessProduct, priceTiers = p.PriceTiers }; }
            var tier = p.PriceTiers.FirstOrDefault(t => Is(t.Key, null));
            if (tier != null) { kind = KindPrice; return new { product = p.Key, tier }; }
        }
        return null;
    }

    internal static string RecordJson(object record) => JsonSerializer.Serialize(record, record?.GetType() ?? typeof(object), DtoJson);
}
