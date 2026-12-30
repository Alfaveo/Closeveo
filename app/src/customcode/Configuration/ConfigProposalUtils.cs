namespace Closeveo;

using System.Text.Json;

public static class ConfigProposalUtils
{
    public const string StatusPreview = "PREVIEW";
    public const string StatusApplied = "APPLIED";
    public const string StatusRejected = "REJECTED";
    public const string StatusStale = "STALE";
    public const string StatusFailed = "FAILED";

    public const string StatusGenerating = "GENERATING";

    public const string ReadRecordName = "read_record";

    public static string Answer(AppDatabase db, Product product, ProductChat message)
    {
        var root = ConfigurationVersions.RootOf(product);
        var setting = PromptLookup.Require(db, DefaultPromptFor.PRODUCT_CHAT, product, App.Translations.Proposals.CfgPurposeProductChat);
        var spec = AiService.ResolveSpec(setting);
        var baseExport = ConfigChangeSet.BaseExport(db, root);
        var input = ProductChatUtils.BuildProductContext(db, product, message, ConfigChangeSet.RecordsOutline(baseExport));

        ToolLoopResult run;
        using (AiCostLedger.Label(setting.Name))
            run = ToolLoop.Run(db, spec, setting.Prompt + "\n\n" + ConfigChangeSet.Instructions, input,
                new List<ITool> { new ReadRecord(baseExport) }, Budget(), new ToolContext { Db = db });

        var reply = ConfigChangeSet.Parse(run.Text);
        var sb = new StringBuilder(string.IsNullOrWhiteSpace(reply.Message) ? "*(" + App.Translations.Proposals.CfgNoMessage + ")*" : reply.Message);
        if (reply.Ops.Count > 0 && root != null)
        {
            var proposal = Create(db, product, message, run.Text, reply);
            sb.Append("\n\n---\n");
            if (proposal == null)
                sb.Append("**").Append(App.Translations.Proposals.CfgNoProposal).Append("** ").Append(App.Translations.Proposals.CfgNoneApplicable);
            else
                sb.Append($"**{App.Translations.Proposals.CfgProposal} [{proposal.Name}](/app/config-proposal-detail/{proposal.Id})**: ")
                  .Append(Texts.Format(App.Translations.Proposals.CfgRecordsOpen, ConfigChangeSet.ParseRecords(proposal.Changes).Count));
            var refused = reply.Rejected.ToList();
            if (proposal != null && !string.IsNullOrWhiteSpace(proposal.Error)) refused.Add(proposal.Error);
            else if (proposal == null) refused.AddRange(Refusals(db, root, product, reply.Ops));
            foreach (var r in refused) sb.Append("\n- ").Append(r);
        }
        else if (reply.Rejected.Count > 0)
            foreach (var r in reply.Rejected) sb.Append("\n- ").Append(r);
        if (reply.Truncated) sb.Append("\n\n*").Append(App.Translations.Proposals.CfgCutOff).Append("*");
        return sb.ToString();
    }

    internal static ToolBudget Budget()
    {
        var b = new ToolBudget { MaxTurns = 8, MaxDuration = TimeSpan.FromMinutes(5), MaxResultChars = 400_000, MaxResultCharsEach = 150_000 };
        b.MaxCallsPerTool[ReadRecordName] = 20;
        return b;
    }

    public sealed class ReadRecord : ITool
    {
        private readonly SettingsExportDto export;
        private readonly string name;
        private readonly string list;
        public ReadRecord(SettingsExportDto export, string name = ReadRecordName, string list = "CONFIGURATION RECORDS")
        {
            this.export = export;
            this.name = name;
            this.list = list;
        }
        public string Name => name;
        public string Description =>
            $"Returns one configuration record by its id from the {list} list: every field, "
            + "with the whole body (activity description, document template body, prompt text). Product stylesheets and logos are left out.";
        public string ParametersSchema => """
            {"type":"object","properties":{"id":{"type":"string","description":"The id of the record from the list"}},"required":["id"]}
            """;

        public ToolResult Execute(ToolContext context, JsonElement args)
        {
            var id = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("id", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() : null;
            if (string.IsNullOrEmpty(id)) return ToolResult.Error("give the id");
            var record = ConfigChangeSet.ReadRecord(export, id, out var kind);
            if (record == null) return ToolResult.Error($"no record with id '{id}' in this product family");
            return new ToolResult { Json = ConfigChangeSet.RecordJson(new { kind, record }) };
        }
    }

    public static ConfigProposal Create(AppDatabase db, Product product, ProductChat chat, string raw, ConfigChangeSet.Reply reply)
    {
        var root = ConfigurationVersions.RootOf(product);
        var baseExport = ConfigChangeSet.BaseExport(db, root);
        var merge = ConfigChangeSet.Merge(baseExport, reply.Ops, product.Id.ToString());
        if (!merge.Applied.Any())
            return null;
        var baseVersion = ConfigurationVersions.Capture(db, root, ConfigurationVersions.SourceManual, "changes made in the application");
        var proposal = db.ConfigProposalSet.Add(new ConfigProposal
        {
            Name = Title(reply, merge),
            Status = StatusPreview,
            Product = product,
            Chat = chat,
            Message = reply.Message ?? "",
            Changes = KeepOnly(raw, merge.Applied.Select(o => o.Op.Index).ToHashSet()),
            BaseHash = ConfigurationVersions.LiveManifest(db, root).Hash,
            BaseVersion = baseVersion,
            Error = string.Join("\n", merge.Refused.Select(o => Texts.Format(App.Translations.Proposals.CfgRecordRefused, o.Op.Index, o.Op.Kind, o.Op.Ref, o.Error))),
        });
        db.SaveChangesWithoutEventPropagation();
        App.Log.Info($"ConfigProposal: '{proposal.Name}' on '{root.Name}' v{baseVersion?.Number}, {merge.Applied.Count()} record(s), {merge.Refused.Count()} refused.");
        return proposal;
    }

    private static IEnumerable<string> Refusals(AppDatabase db, Product root, Product product, IEnumerable<ConfigChangeSet.Op> ops) =>
        ConfigChangeSet.Merge(ConfigChangeSet.BaseExport(db, root), ops, product.Id.ToString()).Refused
            .Select(o => Texts.Format(App.Translations.Proposals.CfgRecordRefused, o.Op.Index, o.Op.Kind, o.Op.Ref, o.Error));

    private static string Title(ConfigChangeSet.Reply reply, ConfigChangeSet.MergeResult merge)
    {
        var names = merge.Applied.Select(o => (o.IsNew ? "new " : o.Op.Action == ConfigChangeSet.OpArchive ? "archive " : "") + o.Op.Kind + " " + o.Name).ToList();
        var text = string.Join(", ", names.Take(3)) + (names.Count > 3 ? " " + Texts.Format(App.Translations.Proposals.CfgAndMore, names.Count - 3) : "");
        return text.Length <= 150 ? text : text.Substring(0, 147) + "...";
    }

    internal static string KeepOnly(string raw, HashSet<int> indexes)
    {
        var lines = (HtmlUtils.StripCodeFences(raw ?? "") ?? "").ReplaceLineEndings("\n").Split('\n');
        var sb = new StringBuilder();
        var record = 0;
        var keep = false;

        foreach (var line in lines)
        {
            if (line.Trim() == ConfigChangeSet.RecordMarker) { record++; keep = indexes.Contains(record); }
            if (keep) sb.Append(line).Append('\n');
        }
        return sb.ToString();
    }

    public static CommandResult Apply(AppDatabase db, ConfigProposal proposal, AppUser decidedBy)
    {
        if (proposal == null) return new CommandResult(false, App.Translations.Proposals.CfgNoProposalShort);
        if (proposal.Status != StatusPreview && proposal.Status != StatusStale)
            return new CommandResult(false, Texts.Format(App.Translations.Proposals.CfgOnlyPreviewApplies, StatusText(proposal.Status)));
        var root = ConfigurationVersions.RootOf(proposal.Product);
        if (ConfigurationVersions.LiveManifest(db, root).Hash != proposal.BaseHash)
        {
            proposal.Status = StatusStale;
            db.SaveChanges();
            return new CommandResult(false, App.Translations.Proposals.CfgChangedSince);
        }

        var preview = Build(db, proposal);
        if (preview.Merge.Refused.Any())
            return new CommandResult(false, Texts.Format(App.Translations.Proposals.CfgSomeNoLonger, string.Join(" ", preview.Merge.Refused.Select(o => o.Error))));
        if (preview.NewErrors.Count > 0)
            return new CommandResult(false, Texts.Format(App.Translations.Proposals.CfgValidatorRefuses, string.Join(" | ", preview.NewErrors)));

        var yaml = YamlExportUtils.SerializeToYaml(preview.Merge.Merged);
        SettingsImportOrchestrator.Result import;
        try
        {
            import = SettingsImportOrchestrator.Run(db, yaml, new SettingsImportOrchestrator.Options
            {
                FileName = $"proposal {proposal.Name}",
                TargetTenant = root.Tenant,
                Validate = false,
                CaptureVersion = false,
            });
        }
        catch (Exception ex)
        {
            import = new SettingsImportOrchestrator.Result { Ok = false, Message = $"{ex.GetType().Name}: {ex.Message}" };
        }
        if (!import.Ok)
            return Failed(db, proposal, import.Message);

        string identity = null;
        try { identity = AnalysisAutopilot.OnApplied(db, proposal, decidedBy); }
        catch (Exception ex) { App.Log.Warning($"ConfigProposal '{proposal.Name}': the identity and look were not written ({ex.Message})."); }

        var version = ConfigurationVersions.Capture(db, root, ConfigurationVersions.SourceApply, $"proposal: {proposal.Name}", proposal.Analysis);
        proposal.Status = StatusApplied;

        if (proposal.Analysis != null && proposal.Analysis.Status == AnalysisStatus.APPROVED)
        {
            proposal.Analysis.Status = AnalysisStatus.APPLIED;

            foreach (var older in db.ProcessAnalysisSet.Where(a => a.Status == AnalysisStatus.APPLIED && a.Id != proposal.Analysis.Id).ToList()
                         .Where(a => ConfigurationVersions.RootOf(a.Product)?.Id == root.Id))
                older.Status = AnalysisStatus.SUPERSEDED;
        }
        proposal.AppliedVersion = version;
        proposal.DecidedAt = DateTime.Now;
        proposal.DecidedBy = decidedBy;
        foreach (var other in db.ConfigProposalSet.Where(p => p.Status == StatusPreview && p.Id != proposal.Id).ToList()
                     .Where(p => ConfigurationVersions.RootOf(p.Product)?.Id == root.Id))
            other.Status = StatusStale;
        db.SaveChanges();
        return new CommandResult(true, Texts.Format(App.Translations.Proposals.CfgApplied, version?.Number, root.Name)
            + (identity == null ? "" : " " + Texts.Format(App.Translations.Proposals.CfgWritten, identity)));
    }

    private static CommandResult Failed(AppDatabase db, ConfigProposal proposal, string why)
    {
        App.Log.Warning($"ConfigProposal '{proposal.Name}': the import failed ({why}); restoring the base version.");
        var restored = proposal.BaseVersion == null ? null : ConfigurationVersions.Restore(db, proposal.BaseVersion);
        proposal.Status = StatusFailed;
        proposal.Error = Texts.Format(App.Translations.Proposals.CfgImportFailed, why) + (restored == null ? "" : $"\n{restored.Message}");
        db.SaveChanges();
        return new CommandResult(false, proposal.Error);
    }

    public static CommandResult Rebase(AppDatabase db, ConfigProposal proposal)
    {
        if (proposal == null) return new CommandResult(false, App.Translations.Proposals.CfgNoProposalShort);
        if (proposal.Status != StatusPreview && proposal.Status != StatusStale)
            return new CommandResult(false, Texts.Format(App.Translations.Proposals.CfgNothingToRebase, StatusText(proposal.Status)));
        var root = ConfigurationVersions.RootOf(proposal.Product);
        proposal.BaseVersion = ConfigurationVersions.Capture(db, root, ConfigurationVersions.SourceManual, "changes made in the application");
        proposal.BaseHash = ConfigurationVersions.LiveManifest(db, root).Hash;
        var preview = Build(db, proposal);
        proposal.Status = StatusPreview;
        proposal.Error = string.Join("\n", preview.Merge.Refused.Select(o => Texts.Format(App.Translations.Proposals.CfgRecordRefused, o.Op.Index, o.Op.Kind, o.Op.Ref, o.Error)));
        db.SaveChanges();
        return new CommandResult(true, Texts.Format(App.Translations.Proposals.CfgRebased, proposal.BaseVersion?.Number)
            + (preview.Merge.Refused.Any() ? " " + Texts.Format(App.Translations.Proposals.CfgRecordsNoLonger, preview.Merge.Refused.Count()) : ""));
    }

    public static CommandResult Reject(AppDatabase db, ConfigProposal proposal, AppUser decidedBy)
    {
        if (proposal == null) return new CommandResult(false, App.Translations.Proposals.CfgNoProposalShort);
        if (proposal.Status == StatusApplied) return new CommandResult(false, App.Translations.Proposals.CfgAlreadyApplied);
        proposal.Status = StatusRejected;
        proposal.DecidedAt = DateTime.Now;
        proposal.DecidedBy = decidedBy;
        db.SaveChanges();
        return new CommandResult(true, App.Translations.Proposals.CfgRejected);
    }

    public static AppUser UserOf(AppDatabase db, IBusinessContext ctx) =>
        ctx?.User == null ? null : db.AppUserSet.FirstOrDefault(u => u.Account == ctx.User);

    public sealed class Preview
    {
        public SettingsExportDto Base;
        public ConfigChangeSet.MergeResult Merge;
        public List<ConfigChangeSet.RecordChange> Changes = new List<ConfigChangeSet.RecordChange>();

        public List<string> NewErrors = new List<string>();
        public List<string> NewWarnings = new List<string>();
        public bool Stale;
    }

    public static Preview Build(AppDatabase db, ConfigProposal proposal)
    {
        var root = ConfigurationVersions.RootOf(proposal.Product);
        var p = new Preview { Base = ConfigChangeSet.BaseExport(db, root) };
        p.Merge = ConfigChangeSet.Merge(p.Base, ConfigChangeSet.ParseRecords(proposal.Changes), proposal.Product.Id.ToString());
        p.Changes = ConfigChangeSet.Compare(p.Base, p.Merge.Merged);
        var options = ValidatorOptions(db);
        var before = SettingsValidator.Validate(p.Base, options);
        var after = SettingsValidator.Validate(p.Merge.Merged, options);
        p.NewErrors = after.Errors.Except(before.Errors).ToList();
        p.NewWarnings = after.Warnings.Except(before.Warnings).ToList();
        p.Stale = ConfigurationVersions.LiveManifest(db, root).Hash != proposal.BaseHash;
        return p;
    }

    private static SettingsValidator.Options ValidatorOptions(AppDatabase db)
    {
        var products = db.ProductSet.ToList();

        var into = TenantConfig.AmbientTenant(db);
        return new SettingsValidator.Options
        {
            Demo = false,
            ExistingActivityIds = new HashSet<string>(db.DefaultActivitySet.Select(a => a.Id).ToList().Select(id => id.ToString()), StringComparer.OrdinalIgnoreCase),

            ExistingTemplateIds = new HashSet<string>(
                (into == null ? db.DocumentTemplateSet : Scope.OfTenant(db, into, db.DocumentTemplateSet)).Select(t => t.Id).ToList().Select(id => id.ToString()), StringComparer.OrdinalIgnoreCase),
            ExistingProducts = new HashSet<string>(products.Select(x => x.Id.ToString()).Concat(products.Select(x => SettingsValidator.NameKey(x.Name))), StringComparer.Ordinal),
        };
    }

    public static List<(string Template, int Open)> Impact(AppDatabase db, Preview preview)
    {
        var affected = Affected(preview.Base, preview.Changes);
        var result = new List<(string Template, int Open)>();

        var ids = ParseIds(affected.Activities);
        if (ids.Count > 0)
        {
            var open = db.ActivitySet.Where(a => a.DefaultActivity != null && ids.Contains(a.DefaultActivity.Id)
                    && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI))
                .Select(a => a.DefaultActivity.Id).ToList();
            result.AddRange(ids.Select(id => (preview.Base.DefaultActivities.FirstOrDefault(a => a.Id == id)?.Name ?? id.ToString(), open.Count(x => x == id))));
        }

        var templateIds = ParseIds(affected.Templates);
        if (templateIds.Count > 0)
        {
            var drafts = db.GeneratedDocumentSet.Where(d => d.DocumentTemplate != null && templateIds.Contains(d.DocumentTemplate.Id)
                    && d.DocumentStatus == DocumentStatus.NEW)
                .Select(d => d.DocumentTemplate.Id).ToList();
            result.AddRange(templateIds.Select(id => (preview.Base.DocumentTemplates.FirstOrDefault(t => t.Id == id)?.Name ?? id.ToString(), drafts.Count(x => x == id))));
        }

        return result.Where(x => x.Open > 0).OrderByDescending(x => x.Open).ToList();
    }

    private static List<Guid> ParseIds(IEnumerable<string> keys) =>
        keys.Select(k => Guid.TryParse(k, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).Distinct().ToList();

    internal static (HashSet<string> Activities, HashSet<string> Templates) Affected(SettingsExportDto baseExport, IEnumerable<ConfigChangeSet.RecordChange> changes)
    {
        var changed = (changes ?? Enumerable.Empty<ConfigChangeSet.RecordChange>()).Where(c => c.What != "new").ToList();
        var activities = new HashSet<string>(changed.Where(c => c.Kind == ConfigChangeSet.KindActivity).Select(c => c.Key), StringComparer.OrdinalIgnoreCase);
        var templates = new HashSet<string>(changed.Where(c => c.Kind == ConfigChangeSet.KindTemplate).Select(c => c.Key), StringComparer.OrdinalIgnoreCase);
        var prompts = changed.Where(c => c.Kind == ConfigChangeSet.KindPrompt).Select(c => c.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var t in baseExport?.DocumentTemplates ?? new List<DocumentTemplateDto>())
            if ((t.FillPromptKey != null && prompts.Contains(t.FillPromptKey)) || (t.BriefPromptKey != null && prompts.Contains(t.BriefPromptKey)))
                templates.Add(t.Key);
        foreach (var a in baseExport?.DefaultActivities ?? new List<DefaultActivitySettingsDto>())
            if ((a.InputPromptKey != null && prompts.Contains(a.InputPromptKey)) || (a.OutputPromptKey != null && prompts.Contains(a.OutputPromptKey))
                || (a.DocumentTemplateKey != null && templates.Contains(a.DocumentTemplateKey)))
                activities.Add(a.Key);
        return (activities, templates);
    }

    public static string PreviewHtml(AppDatabase db, ConfigProposal proposal)
    {
        if (proposal == null) return "";
        var root = ConfigurationVersions.RootOf(proposal.Product);
        var sb = new StringBuilder();
        sb.Append("<p><strong>").Append(FactSheet.Enc(StatusText(proposal.Status))).Append("</strong> · ")
          .Append(FactSheet.Enc(root?.Name)).Append(proposal.BaseVersion != null ? FactSheet.Enc(Texts.Format(App.Translations.Proposals.CfgMadeOn, proposal.BaseVersion.Number)) : "")
          .Append(proposal.AppliedVersion != null ? FactSheet.Enc(Texts.Format(App.Translations.Proposals.CfgAppliedAs, proposal.AppliedVersion.Number)) : "")
          .Append(proposal.DecidedBy != null ? " " + FactSheet.Enc(Texts.Format(App.Translations.Proposals.CfgBy, proposal.DecidedBy.Name)) : "")
          .Append(proposal.DecidedAt.HasValue ? $" ({proposal.DecidedAt.Value.ToString("d. M. yyyy H:mm", System.Globalization.CultureInfo.InvariantCulture)})" : "")
          .Append("</p>");
        if (!string.IsNullOrWhiteSpace(proposal.Message))
            sb.Append("<div class=\"proposal-message\" style=\"background:#f2f5f4;border-radius:6px;padding:8px 12px;margin:8px 0\">")
              .Append(DealImportUtils.SafeHtml(HtmlUtils.EnsureHtml(proposal.Message))).Append("</div>");
        if (proposal.Status == StatusGenerating)
            sb.Append("<p style=\"color:#131b1f\"><strong>").Append(FactSheet.Enc(App.Translations.Proposals.CfgGeneratorWriting)).Append("</strong> ")
              .Append(FactSheet.Enc(App.Translations.Proposals.CfgReloadLater)).Append("</p>");
        if (proposal.Status != StatusPreview && proposal.Status != StatusStale && proposal.Status != StatusGenerating)
        {
            if (proposal.BaseVersion != null && proposal.AppliedVersion != null)
            {
                var changes = ConfigurationVersions.Diff(ConfigurationVersions.ManifestOf(proposal.BaseVersion), ConfigurationVersions.ManifestOf(proposal.AppliedVersion));
                sb.Append("<p>").Append(FactSheet.Enc(Texts.Format(App.Translations.Proposals.CfgAgainst, proposal.AppliedVersion.Number, proposal.BaseVersion.Number))).Append(" ")
                  .Append(changes.Count == 0 ? FactSheet.Enc(App.Translations.Proposals.CfgNoChange) : FactSheet.Enc(string.Join("; ", changes.Select(c => $"{c.What} {c.Kind} {c.Name}")))).Append(".</p>");
            }
            if (!string.IsNullOrWhiteSpace(proposal.Error)) sb.Append("<p style=\"color:#a3261b;white-space:pre-wrap\">").Append(FactSheet.Enc(proposal.Error)).Append("</p>");
            return sb.ToString();
        }

        Preview preview;
        try { preview = Build(db, proposal); }
        catch (Exception ex)
        {
            return sb.Append("<p style=\"color:#a3261b\">").Append(FactSheet.Enc(Texts.Format(App.Translations.Proposals.CfgPreviewFailed, ex.Message))).Append("</p>").ToString();
        }
        if (preview.Stale)
            sb.Append("<p style=\"color:#8a4b08\"><strong>").Append(FactSheet.Enc(App.Translations.Proposals.CfgChangedSinceShort)).Append("</strong> ").Append(FactSheet.Enc(App.Translations.Proposals.CfgRebaseHint)).Append("</p>");
        if (preview.NewErrors.Count > 0)
            sb.Append("<p style=\"color:#a3261b\"><strong>").Append(FactSheet.Enc(App.Translations.Proposals.CfgValidatorRefusesShort)).Append("</strong></p><ul>")
              .Append(string.Concat(preview.NewErrors.Take(20).Select(e => "<li>" + FactSheet.Enc(e) + "</li>"))).Append("</ul>");
        var refused = preview.Merge.Refused.Select(o => Texts.Format(App.Translations.Proposals.CfgRecordRefused, o.Op.Index, o.Op.Kind, o.Op.Ref, o.Error)).ToList();
        if (refused.Count > 0)
            sb.Append("<p style=\"color:#a3261b\"><strong>").Append(FactSheet.Enc(App.Translations.Proposals.CfgRecordsNoLongerShort)).Append("</strong></p><ul>")
              .Append(string.Concat(refused.Select(e => "<li>" + FactSheet.Enc(e) + "</li>"))).Append("</ul>");
        if (preview.NewWarnings.Count > 0)
            sb.Append("<p style=\"color:#8a4b08\">").Append(FactSheet.Enc(App.Translations.Proposals.CfgWarnings)).Append(" ").Append(FactSheet.Enc(string.Join(" | ", preview.NewWarnings.Take(10)))).Append("</p>");

        sb.Append(AnalysisAutopilot.IdentityPreviewHtml(db, proposal));
        var impact = Impact(db, preview);
        sb.Append("<p><strong>").Append(FactSheet.Enc(App.Translations.Proposals.CfgOpenWork)).Append("</strong>: ").Append(impact.Count == 0
            ? FactSheet.Enc(App.Translations.Proposals.CfgNoOpenWork)
            : FactSheet.Enc(string.Join(", ", impact.Select(i => $"{i.Template} ({i.Open})")))
              + " " + FactSheet.Enc(App.Translations.Proposals.CfgOpenKeepText)).Append("</p>");

        var reasons = preview.Merge.Applied.Where(o => o.Op.Reason != null).GroupBy(o => o.Name ?? o.Op.Ref)
            .ToDictionary(g => g.Key, g => g.First().Op.Reason);
        sb.Append("<h4>").Append(FactSheet.Enc(Texts.Format(App.Translations.Proposals.CfgChangesCount, preview.Changes.Count))).Append("</h4>");
        if (preview.Changes.Count == 0)
            sb.Append("<p>").Append(FactSheet.Enc(App.Translations.Proposals.CfgChangesNothing)).Append("</p>");
        foreach (var c in preview.Changes)
        {
            sb.Append("<div class=\"proposal-record\" style=\"border-left:3px solid ")
              .Append(c.What == "new" ? "#1e6b4f" : c.What == "archived" ? "#a3261b" : "#131b1f")
              .Append(";padding:4px 10px;margin:10px 0\"><p><strong>").Append(FactSheet.Enc($"{c.What} {c.Kind}: {c.Name}")).Append("</strong>");
            if (reasons.TryGetValue(c.Name ?? c.Key, out var why)) sb.Append(" – ").Append(FactSheet.Enc(why));
            sb.Append("</p>");
            if (c.What == "changed")
                foreach (var f in c.Fields)
                {
                    var longText = (f.Before?.Length ?? 0) > 120 || (f.After?.Length ?? 0) > 120;
                    sb.Append("<div><em>").Append(FactSheet.Enc(f.Field)).Append("</em>: ");
                    if (longText) sb.Append(TextDiff.Html(f.Before, f.After));
                    else sb.Append(FactSheet.Enc(f.Before ?? "(empty)")).Append(" → ").Append(FactSheet.Enc(f.After ?? "(empty)"));
                    sb.Append("</div>");
                }
            else if (c.What == "new")
                foreach (var f in c.Fields.Where(f => f.After != null))
                    sb.Append("<div><em>").Append(FactSheet.Enc(f.Field)).Append("</em>: ")
                      .Append(FactSheet.Enc(f.After.Length > 300 ? f.After.Substring(0, 300) + "…" : f.After)).Append("</div>");
            sb.Append("</div>");
        }
        return sb.ToString();
    }

    public static string StatusText(string status) => status switch
    {
        StatusPreview => App.Translations.Proposals.CfgStatusPreview,
        StatusApplied => App.Translations.Proposals.CfgStatusApplied,
        StatusRejected => App.Translations.Proposals.CfgStatusRejected,
        StatusStale => App.Translations.Proposals.CfgStatusStale,
        StatusFailed => App.Translations.Proposals.CfgStatusFailed,
        StatusGenerating => App.Translations.Proposals.CfgStatusGenerating,
        _ => status ?? "",
    };
}
