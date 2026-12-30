namespace Closeveo;

public static class ConfigGenerator
{
    public const string QueueName = "Generate configuration";
    public const string StepProcess = "process";
    public const string StepContent = "content";
    public const string StepFinish = "finish";

    public const int MaxRecords = 80;

    internal const string ProcessInstructions = ConfigChangeSet.MessageFormat
        + "PART 2 - ALWAYS. The record blocks of the WHOLE configuration the brief asks for.\n\n"
        + ConfigChangeSet.RecordFormat
        + @"- Write the frame only: products (editions), price tiers with their items, activity templates with their fields and
  rules (activityResultConfig), prompts (name, defaultPromptFor, aiModelKey from the reference), document templates
  (name, documentType, documentRules), inquiry sources and deal settings. Leave every body out - no @@@TEXT, no @@@EDIT: the
  descriptions of the steps, the prompt texts and the document bodies are written afterwards, one by one.
- A document of the process (an offer, a contract) is a document template that a rule creates: put its key in
  nextTemplatesKeys of the rule of the step after which it is written (or of a rule of another document template),
  never a step of its own. Where the reference configuration still has a step that creates a document, write the
  rule instead.
- Every new record has a key; references between new records use those keys (inputPromptKey, defaultActivitiesKeys
  and nextTemplatesKeys in the rules, nextActivitiesKeys and nextTemplatesKeys in documentRules, fillPromptKey and
  briefPromptKey of a document template, defaultActivityKey of a deal setting, productKey of a new edition).
- At most 80 records. Never change or archive a record of the REFERENCE configuration - it is not this family.
- The message says what you set up and lists what the brief left open.
"
        + ConfigChangeSet.MarkerRule;

    internal const string ContentInstructions = ConfigChangeSet.MessageFormat
        + "PART 2 - ALWAYS. Exactly one record block for THE RECORD TO WRITE, with its key and kind, followed by its body:\n\n"
        + ConfigChangeSet.RecordFormat
        + @"- Write only THE RECORD TO WRITE: {""kind"": ""<kind>"", ""key"": ""<key>""} as given in the input (it has no id
  yet), its body in one @@@TEXT block (the field named in the input), and in ""fields"" only what belongs to the body
  (an e-mail step also its emailSubject). Never another record.
- Build the body like the most similar record of the REFERENCE configuration (read it with read_reference): the same
  HTML structure, classes and merge fields, with the content of THIS client from the brief.
- The message is one sentence: what you wrote.
"
        + ConfigChangeSet.MarkerRule;

    public static CommandResult Request(AppDatabase db, ProcessAnalysis analysis)
    {
        if (analysis == null) return new CommandResult(false, App.Translations.Analysis.Analysis);

        var autopilot = analysis.Autopilot && analysis.Status == AnalysisStatus.BRIEF;
        if (!AnalysisRules.CanPropose(analysis) && !autopilot)
            return new CommandResult(false, Texts.Format(App.Translations.Analysis.ConfigurationGeneratedApprovedBriefAnalysis, AnalysisRules.StatusName(analysis)));
        if (analysis.Product == null) return new CommandResult(false, App.Translations.Analysis.AnalysisHasProductConfigure);
        if (db.ConfigProposalSet.Any(p => p.Analysis == analysis && p.Status == ConfigProposalUtils.StatusGenerating))
            return new CommandResult(false, App.Translations.Analysis.ConfigurationAnalysisBeingGeneratedAlready);

        var root = ConfigurationVersions.RootOf(analysis.Product);
        var baseVersion = ConfigurationVersions.Capture(db, root, ConfigurationVersions.SourceManual, "changes made in the application");
        var proposal = db.ConfigProposalSet.Add(new ConfigProposal
        {
            Name = Shorten($"Configuration from {analysis.Name}", 150),
            Status = ConfigProposalUtils.StatusGenerating,
            Product = analysis.Product,
            Analysis = analysis,
            Message = "",
            Changes = "",
            Error = "",
            BaseHash = ConfigurationVersions.LiveManifest(db, root).Hash,
            BaseVersion = baseVersion,
        });
        db.SaveChanges();
        Enqueue(db, proposal, StepProcess, null);
        return new CommandResult(true, App.Translations.Analysis.GeneratorStarted);
    }

    private static void Enqueue(AppDatabase db, ConfigProposal proposal, string step, string key) =>
        EngineQueue.Enqueue(db, EngineQueue.KindGenerate, QueueName, payload: $"{proposal.Id}|{step}|{key}",
            detail: Shorten($"{proposal.Analysis?.Name}: {step} {key}".Trim(), 200));

    public static string RunQueued(AppDatabase db, EngineRun row)
    {
        var parts = (row?.Payload ?? "").Split('|');
        if (parts.Length < 2 || !Guid.TryParse(parts[0], out var id))
            throw new BusinessException(App.Translations.Analysis.GeneratorRowCarriesProposal);
        var proposal = db.ConfigProposalSet.FirstOrDefault(p => p.Id == id)
            ?? throw new BusinessException(Texts.Format(App.Translations.Analysis.ProposalLongerExists, id));
        if (proposal.Status != ConfigProposalUtils.StatusGenerating)
            return $"skipped: the proposal is {proposal.Status.ToLowerInvariant()}";
        var step = parts[1];
        var key = parts.Length > 2 && parts[2].Length > 0 ? parts[2] : null;

        switch (step)
        {
            case StepProcess:
                try { return RunProcess(db, proposal); }
                catch (Exception ex) { Fail(db, proposal, Texts.Format(App.Translations.Analysis.FrameCouldGenerated, ex.Message)); throw; }
            case StepContent:
                try { return RunContent(db, proposal, key); }
                catch (Exception ex)
                {

                    Note(db, proposal, error: $"The body of '{key}' was not written: {ex.Message}");
                    EnqueueNext(db, proposal, key);
                    throw;
                }
            case StepFinish:
                return Finish(db, proposal);
            default:
                throw new BusinessException(Texts.Format(App.Translations.Analysis.UnknownGeneratorStep, step));
        }
    }

    private static string RunProcess(AppDatabase db, ConfigProposal proposal)
    {
        var analysis = proposal.Analysis ?? throw new BusinessException(App.Translations.Analysis.ProposalHasAnalysis);
        var product = proposal.Product;
        var root = ConfigurationVersions.RootOf(product);
        var setting = PromptLookup.Require(db, DefaultPromptFor.GEN_PROCESS, product, "the configuration generator (frame)");
        var baseExport = ConfigChangeSet.BaseExport(db, root);
        var reference = ReferenceExport(db, analysis);
        var input = Input(db, analysis, baseExport, reference, null);

        var run = Loop(db, setting, ProcessInstructions, input, baseExport, reference);
        var reply = ConfigChangeSet.Parse(run.Text, MaxRecords);
        var merge = ConfigChangeSet.Merge(baseExport, reply.Ops, product.Id.ToString());

        if (merge.Refused.Any() || reply.Rejected.Count > 0)
        {
            var problems = Problems(reply, merge);
            var retry = Loop(db, setting, ProcessInstructions, input + "\n## YOUR PREVIOUS ANSWER - THESE RECORDS WERE REFUSED\n" + problems
                + "\nWrite the WHOLE answer again with these records corrected.\n", baseExport, reference);
            var reply2 = ConfigChangeSet.Parse(retry.Text, MaxRecords);
            var merge2 = ConfigChangeSet.Merge(baseExport, reply2.Ops, product.Id.ToString());
            if (merge2.Applied.Count() >= merge.Applied.Count())
            {
                run = retry; reply = reply2; merge = merge2;
            }
        }
        if (!merge.Applied.Any())
            throw new BusinessException(App.Translations.Analysis.GeneratorNothing + " " + Problems(reply, merge));

        proposal.Changes = ConfigProposalUtils.KeepOnly(run.Text, merge.Applied.Select(o => o.Op.Index).ToHashSet());
        proposal.Message = (reply.Message ?? "").Trim() + "\n\n**" + App.Translations.Analysis.GeneratedHeading + "**\n- " + Texts.Format(App.Translations.Analysis.GeneratedFrame, merge.Applied.Count());
        proposal.Error = Problems(reply, merge);
        db.SaveChangesWithoutEventPropagation();
        EnqueueNext(db, proposal, null);
        return $"frame: {merge.Applied.Count()} record(s), {merge.Refused.Count()} refused";
    }

    public static List<(string Kind, string Key, string Field)> Pending(SettingsExportDto merged, IEnumerable<ConfigChangeSet.Op> ops)
    {
        var list = new List<(string, string, string)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var op in ops.Where(o => o.Id == null && o.Key != null && o.Action == ConfigChangeSet.OpUpsert))
        {
            if (!seen.Add(op.Kind + ":" + op.Key)) continue;
            switch (op.Kind)
            {
                case ConfigChangeSet.KindActivity:
                    var a = merged.DefaultActivities.FirstOrDefault(x => x.Key == op.Key);

                    if (a != null && string.IsNullOrWhiteSpace(a.Description) && (string.IsNullOrEmpty(a.StepOperation) || a.StepOperation == "NONE"))
                        list.Add((op.Kind, op.Key, "description"));
                    break;
                case ConfigChangeSet.KindPrompt:
                    var p = merged.PromptSettings.FirstOrDefault(x => x.Key == op.Key);
                    if (p != null && string.IsNullOrWhiteSpace(p.Prompt)) list.Add((op.Kind, op.Key, "prompt"));
                    break;
                case ConfigChangeSet.KindTemplate:
                    var t = merged.DocumentTemplates.FirstOrDefault(x => x.Key == op.Key);
                    if (t != null && string.IsNullOrWhiteSpace(t.Body)) list.Add((op.Kind, op.Key, "body"));
                    break;
            }
        }
        return list;
    }

    private static List<string> FrameOrder(IEnumerable<ConfigChangeSet.Op> ops) =>
        ops.Where(o => o.Id == null && o.Key != null).Select(o => o.Kind + ":" + o.Key).Distinct().ToList();

    private static void EnqueueNext(AppDatabase db, ConfigProposal proposal, string after)
    {
        var root = ConfigurationVersions.RootOf(proposal.Product);
        var ops = ConfigChangeSet.ParseRecords(proposal.Changes);
        var merged = ConfigChangeSet.Merge(ConfigChangeSet.BaseExport(db, root), ops, proposal.Product.Id.ToString()).Merged;
        var order = FrameOrder(ops);
        var at = after == null ? -1 : order.IndexOf(after);
        var next = Pending(merged, ops).Select(p => (p, i: order.IndexOf(p.Kind + ":" + p.Key))).Where(x => x.i > at).OrderBy(x => x.i).Select(x => x.p).FirstOrDefault();
        if (next.Key != null) Enqueue(db, proposal, StepContent, next.Kind + ":" + next.Key);
        else Enqueue(db, proposal, StepFinish, null);
    }

    private static string RunContent(AppDatabase db, ConfigProposal proposal, string kindKey)
    {
        var colon = (kindKey ?? "").IndexOf(':');
        if (colon <= 0) throw new BusinessException(Texts.Format(App.Translations.Analysis.ContentRowNamesRecord, kindKey));
        var kind = kindKey.Substring(0, colon);
        var key = kindKey.Substring(colon + 1);
        var analysis = proposal.Analysis ?? throw new BusinessException(App.Translations.Analysis.ProposalHasAnalysis);
        var product = proposal.Product;
        var root = ConfigurationVersions.RootOf(product);
        var baseExport = ConfigChangeSet.BaseExport(db, root);
        var ops = ConfigChangeSet.ParseRecords(proposal.Changes);
        var merged = ConfigChangeSet.Merge(baseExport, ops, product.Id.ToString()).Merged;
        var target = Pending(merged, ops).FirstOrDefault(p => p.Kind == kind && p.Key == key);
        if (target.Key == null)
        {
            EnqueueNext(db, proposal, kindKey);
            return $"'{key}' has its body already";
        }

        var setting = PromptLookup.Require(db, DefaultPromptFor.GEN_CONTENT, product, "the configuration generator (content)");
        var record = RecordOf(merged, kind, key);
        var reference = ReferenceExport(db, analysis);
        var task = $"## THE RECORD TO WRITE\nkind: {target.Kind}\nkey: {target.Key}\nfield: {target.Field}\n{ConfigChangeSet.RecordJson(record)}\n";
        var input = Input(db, analysis, merged, reference, task);

        string written = null;
        string problem = null;
        for (var attempt = 0; attempt < 2 && written == null; attempt++)
        {
            var run = Loop(db, setting, ContentInstructions, problem == null ? input : input + "\n## YOUR PREVIOUS ANSWER WAS REFUSED\n" + problem + "\n", merged, reference);
            var reply = ConfigChangeSet.Parse(run.Text);

            var op = reply.Ops.FirstOrDefault(o => o.Kind == target.Kind && (o.Key == key || o.Id == key));
            if (op == null) { problem = "There was no record block with the key " + key + ". " + string.Join(" ", reply.Rejected); continue; }
            var check = ConfigChangeSet.Merge(baseExport, ops.Concat(new[] { op }), product.Id.ToString());
            var outcome = check.Outcomes.Last();
            if (!outcome.Ok) { problem = outcome.Error; continue; }
            if (Pending(check.Merged, ops).Any(p => p.Kind == kind && p.Key == key)) { problem = $"The body ({target.Field}) is still empty - write it in a @@@TEXT block."; continue; }
            written = ConfigProposalUtils.KeepOnly(run.Text, new HashSet<int> { op.Index });
        }
        if (written == null)
            throw new BusinessException(problem ?? App.Translations.Analysis.UsableAnswer);

        proposal.Changes = (proposal.Changes ?? "").TrimEnd('\n') + "\n" + written;
        proposal.Message = (proposal.Message ?? "") + $"\n- {target.Kind} {Name(record) ?? key}: {target.Field}";
        db.SaveChangesWithoutEventPropagation();
        EnqueueNext(db, proposal, kindKey);
        return $"{target.Kind} {key}: {target.Field} written";
    }

    private static string Finish(AppDatabase db, ConfigProposal proposal)
    {
        var preview = ConfigProposalUtils.Build(db, proposal);
        proposal.Status = preview.Merge.Applied.Any() ? ConfigProposalUtils.StatusPreview : ConfigProposalUtils.StatusFailed;
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(proposal.Error)) lines.Add(proposal.Error.Trim());
        lines.AddRange(preview.Merge.Refused.Select(o => $"Record {o.Op.Index} ({o.Op.Kind} {o.Op.Ref}): {o.Error}"));
        if (preview.NewErrors.Count > 0) lines.Add("The validator refuses: " + string.Join(" | ", preview.NewErrors));
        proposal.Error = string.Join("\n", lines.Distinct());
        db.SaveChangesWithoutEventPropagation();
        App.Log.Info($"ConfigGenerator: '{proposal.Name}' done - {preview.Changes.Count} change(s), {preview.NewErrors.Count} validator error(s).");
        return $"{preview.Changes.Count} change(s) ready for review";
    }

    private static void Fail(AppDatabase db, ConfigProposal proposal, string why)
    {
        App.Log.Warning($"ConfigGenerator '{proposal.Name}': {why}");
        proposal.Status = ConfigProposalUtils.StatusFailed;
        proposal.Error = ((proposal.Error ?? "") + "\n" + why).Trim();
        try { db.SaveChangesWithoutEventPropagation(); } catch (Exception) { }
    }

    private static void Note(AppDatabase db, ConfigProposal proposal, string error)
    {
        proposal.Error = ((proposal.Error ?? "") + "\n" + error).Trim();
        try { db.SaveChangesWithoutEventPropagation(); } catch (Exception) { }
    }

    private static SettingsExportDto ReferenceExport(AppDatabase db, ProcessAnalysis analysis)
    {
        var reference = ConfigurationVersions.RootOf(analysis.ReferenceProduct);
        var own = ConfigurationVersions.RootOf(analysis.Product);
        return reference == null || (own != null && reference.Id == own.Id) ? null : ConfigChangeSet.BaseExport(db, reference);
    }

    private static string Input(AppDatabase db, ProcessAnalysis analysis, SettingsExportDto target, SettingsExportDto reference, string task)
    {
        var sb = new StringBuilder();
        sb.Append("## THE APPROVED BRIEF\n").Append(AnalysisRules.StripTags(analysis.Brief ?? "").Trim()).Append("\n\n");
        sb.Append(AnalysisContext.ResearchSection(db, analysis)).Append('\n');
        sb.Append(ConfigChangeSet.RecordsOutline(target).Replace("## CONFIGURATION RECORDS", "## CONFIGURATION RECORDS of this family")).Append('\n');
        if (reference != null)
            sb.Append(ConfigChangeSet.RecordsOutline(reference).Replace("## CONFIGURATION RECORDS", "## REFERENCE CONFIGURATION (read only, read_reference)")
                .Replace("read_record", "read_reference")).Append('\n');
        else
            sb.Append("## REFERENCE CONFIGURATION\n(none - the analysis names no reference configuration)\n\n");
        if (task != null) sb.Append(task);
        return sb.ToString();
    }

    private static ToolLoopResult Loop(AppDatabase db, PromptSetting setting, string instructions, string input, SettingsExportDto target, SettingsExportDto reference)
    {
        var tools = new List<ITool> { new ConfigProposalUtils.ReadRecord(target) };
        if (reference != null) tools.Add(new ConfigProposalUtils.ReadRecord(reference, "read_reference", "REFERENCE CONFIGURATION"));
        var budget = ConfigProposalUtils.Budget();
        budget.MaxTurns = 12;
        budget.MaxDuration = TimeSpan.FromMinutes(8);
        budget.MaxCallsPerTool["read_reference"] = 20;
        using (AiCostLedger.Label(setting.Name))
            return ToolLoop.Run(db, AiService.ResolveSpec(setting), setting.Prompt + "\n\n" + instructions, input, tools, budget, new ToolContext { Db = db });
    }

    private static string Problems(ConfigChangeSet.Reply reply, ConfigChangeSet.MergeResult merge) =>
        string.Join("\n", reply.Rejected.Concat(merge.Refused.Select(o => $"Record {o.Op.Index} ({o.Op.Kind} {o.Op.Ref}): {o.Error}")));

    private static object RecordOf(SettingsExportDto export, string kind, string key) => kind switch
    {
        ConfigChangeSet.KindActivity => export.DefaultActivities.FirstOrDefault(x => x.Key == key),
        ConfigChangeSet.KindPrompt => export.PromptSettings.FirstOrDefault(x => x.Key == key),
        ConfigChangeSet.KindTemplate => export.DocumentTemplates.FirstOrDefault(x => x.Key == key),
        _ => null,
    };

    private static string Name(object record) =>
        record?.GetType().GetProperty("Name")?.GetValue(record) as string;

    private static string Shorten(string text, int max) => text.Length <= max ? text : text.Substring(0, max - 3) + "...";
}
