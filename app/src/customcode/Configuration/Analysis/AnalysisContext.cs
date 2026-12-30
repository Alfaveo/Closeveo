namespace Closeveo;

public static class AnalysisContext
{
    public const int MaxChars = 300_000;
    public const int MaxAttachmentChars = 120_000;

    public static string Build(AppDatabase db, ProcessAnalysis analysis, ProductChat current = null)
    {
        var sb = new StringBuilder();
        sb.Append("## Analysis\n");
        sb.Append("Name: ").Append(analysis.Name).Append('\n');
        sb.Append("Kind: ").Append(string.IsNullOrWhiteSpace(analysis.Kind) ? AnalysisRules.KindInitial : analysis.Kind).Append('\n');
        sb.Append("Status: ").Append(analysis.Status?.Code).Append('\n');
        if (!string.IsNullOrWhiteSpace(analysis.RegistrationNumber))
            sb.Append("Registration number: ").Append(analysis.RegistrationNumber.Trim()).Append('\n');
        if (!string.IsNullOrWhiteSpace(analysis.SourceUrls))
            sb.Append("Source addresses:\n").Append(analysis.SourceUrls.Trim()).Append('\n');
        if (!string.IsNullOrWhiteSpace(analysis.Notes))
            sb.Append("\n## Consultant's notes\n").Append(analysis.Notes.Trim()).Append('\n');
        if (!string.IsNullOrWhiteSpace(analysis.Transcript))
        {
            var transcript = analysis.Transcript.Replace("\r", "").Trim();
            sb.Append("\n## Call transcript\n")
              .Append(transcript.Length <= MaxAttachmentChars ? transcript : transcript.Substring(0, MaxAttachmentChars) + "\n[... cut]").Append('\n');
        }

        var research = ResearchSection(db, analysis);
        if (research.Length > 0)
            sb.Append('\n').Append(research);

        sb.Append('\n').Append(AttachmentsSection(db, analysis));
        if (!string.IsNullOrWhiteSpace(AnalysisRules.StripTags(analysis.Brief)))
            sb.Append("\n## Current brief draft\n").Append(analysis.Brief).Append('\n');

        sb.Append('\n').Append(ConfigOutline(db, analysis.Product));

        if (analysis.Kind == AnalysisRules.KindReview && analysis.Product != null)
        {
            try { sb.Append('\n').Append(ImpactMetrics.Text(ImpactMetrics.Compute(db, analysis.Product))); }
            catch (Exception ex) { App.Log.Warning($"AnalysisContext: the impact of '{analysis.Product.Name}' was not computed ({ex.Message})."); }
        }
        sb.Append('\n').Append(ThreadSection(db, analysis, current));

        var text = sb.ToString();
        return text.Length <= MaxChars ? text : text.Substring(0, MaxChars) + "\n[... cut at " + MaxChars + " characters]";
    }

    internal static string ResearchSection(AppDatabase db, ProcessAnalysis analysis)
    {
        var report = db.ResearchReportSet.Where(r => r.Analysis == analysis && r.Status == CompanyResearch.StatusDone)
            .OrderByDescending(r => r.DateCreated).FirstOrDefault();
        if (report == null || string.IsNullOrWhiteSpace(report.FactsJson))
            return "";
        return "## Research of the company (facts with their sources)\n" + report.FactsJson + "\n";
    }

    internal static string AttachmentsSection(AppDatabase db, ProcessAnalysis analysis)
    {
        var files = db.AttachmentSet.Where(a => a.Analysis == analysis).ToList();
        if (files.Count == 0)
            return "## Documents\n(none attached)\n";
        var sb = new StringBuilder("## Documents\n");
        var used = 0;
        var names = files.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files.OrderBy(f => f.DateCreated))
        {
            sb.Append("### ").Append(f.Name).Append('\n');
            if (!string.IsNullOrWhiteSpace(f.Description))
                sb.Append(f.Description.Trim()).Append('\n');
            if (AnalysisAutopilot.IsRecording(f.Name))
            {
                var transcript = AnalysisAutopilot.TranscriptName(f.Name);
                sb.Append(names.Contains(transcript) ? $"[a recording - its transcript is the document {transcript}]" : "[a recording - not transcribed yet]").Append('\n');
                continue;
            }

            var text = DocumentReader.Text(db, f, analysis.Product);
            if (text == null)
                sb.Append(DocumentReader.UnreadableReason(f.Name) ?? DocumentReader.EmptyReason(f.Name)).Append('\n');
            else if (used >= MaxAttachmentChars)
                sb.Append("[left out: the documents above already fill the input]\n");
            else
            {
                var take = Math.Min(text.Length, MaxAttachmentChars - used);
                sb.Append(text, 0, take).Append(take < text.Length ? "\n[... cut]" : "").Append('\n');
                used += take;
            }
        }
        return sb.ToString();
    }

    internal static string ThreadSection(AppDatabase db, ProcessAnalysis analysis, ProductChat current)
    {
        var rows = db.ProductChatSet.Where(c => c.Analysis == analysis).OrderBy(c => c.DateCreated).ToList();
        var sb = new StringBuilder("## Questions and answers so far\n");
        var any = false;
        foreach (var row in rows)
        {
            if (current != null && row.Id == current.Id) continue;
            if (ProductChatUtils.IsPlaceholder(row.Text)) continue;
            sb.Append(ProductChatUtils.IsFromAssistant(row) ? "**Assistant:** " : "**Consultant:** ").Append((row.Text ?? "").Trim()).Append("\n\n");
            any = true;
        }
        if (!any) sb.Append("(nothing yet)\n");
        return sb.ToString();
    }

    public static string ConfigOutline(AppDatabase db, Product product)
    {
        if (product == null)
            return "## Current configuration\n(no product)\n";
        SettingsExportDto export;
        try { export = YamlExportUtils.BuildExportForProduct(db, product.Id); }
        catch (Exception ex)
        {
            App.Log.Warning($"AnalysisContext: the configuration of '{product.Name}' could not be exported ({ex.Message}).");
            return "## Current configuration\n(could not be read)\n";
        }
        if (export == null)
            return "## Current configuration\n(none)\n";

        string Name<T>(IEnumerable<T> items, Func<T, string> key, Func<T, string> name, string k) =>
            k == null ? null : items.Where(i => key(i) == k).Select(name).FirstOrDefault() ?? k;
        var acts = export.DefaultActivities ?? new List<DefaultActivitySettingsDto>();
        var prompts = export.PromptSettings ?? new List<PromptSettingDto>();
        var products = export.Products ?? new List<ProductSettingsDto>();

        string ActName(string k)
        {
            if (k == null) return null;
            var inFile = acts.FirstOrDefault(a => a.Key == k);
            if (inFile != null) return inFile.Name;
            if (Guid.TryParse(k, out var id))
            {
                var shared = db.DefaultActivitySet.FirstOrDefault(a => a.Id == id);
                if (shared != null) return shared.Name + " (shared)";
            }
            return k;
        }

        string TemplateName(string k)
        {
            if (k == null) return null;
            var inFile = (export.DocumentTemplates ?? new List<DocumentTemplateDto>()).FirstOrDefault(t => t.Key == k);
            if (inFile != null) return inFile.Name;
            if (Guid.TryParse(k, out var id))
            {
                var other = db.DocumentTemplateSet.FirstOrDefault(t => t.Id == id);
                if (other != null) return other.Name + " (another product)";
            }
            return k;
        }

        var sb = new StringBuilder("## Current configuration of the product family\n### Products and price lists\n");
        foreach (var p in products)
        {
            sb.Append("- ").Append(p.Name);
            if (p.ParentProductKey != null) sb.Append(" (under ").Append(Name(products, x => x.Key, x => x.Name, p.ParentProductKey)).Append(')');
            sb.Append(", ").Append(p.Currency);

            if (!string.IsNullOrEmpty(p.OtherProcessProduct)) sb.Append(", a product of another process: ").Append(p.OtherProcessProduct);
            sb.Append('\n');
            foreach (var tier in p.PriceTiers ?? new List<PriceTierDto>())
            {
                if (tier.Archived == true) continue;
                sb.Append("  - price tier ").Append(tier.Name).Append(": ");
                sb.Append(string.Join("; ", (tier.PriceItems ?? new List<PriceItemDto>()).Select(i =>
                    $"{i.Name} [{i.PriceItemType}{(i.Recurring ? ", recurring" : "")}] {Price(i)}")));
                sb.Append('\n');
            }
        }
        sb.Append("### Document templates\n");
        foreach (var t in (export.DocumentTemplates ?? new List<DocumentTemplateDto>()).Where(t => t.Archived != true))
            sb.Append("- ").Append(t.Name).Append(" (").Append(t.DocumentType).Append(")\n");
        sb.Append("### Steps (activity templates) and their rules\n");
        foreach (var a in acts.Where(a => a.Archived != true))
        {
            sb.Append("- ").Append(a.Name).Append(" [").Append(a.Type);
            if (!string.IsNullOrEmpty(a.StepOperation) && a.StepOperation != "NONE") sb.Append(", ").Append(a.StepOperation).Append(" from ").Append(a.StepInputSource);
            if (a.ImplicitStep == true) sb.Append(", implicit after ").Append(string.Join("/", a.ImplicitAfterTypes ?? new List<string>()));
            if (a.DefaultActivityState == "SEND") sb.Append(", sends itself");
            sb.Append(']');
            var promptNames = new[] { a.InputPromptKey, a.OutputPromptKey }.Where(k => k != null).Select(k => Name(prompts, x => x.Key, x => x.Name, k)).ToList();
            if (promptNames.Count > 0) sb.Append(" prompts: ").Append(string.Join(", ", promptNames));

            var stepKey = StepKeys.Normalize(a.StepKey);
            if (stepKey.Length > 0 && stepKey != StepKeys.FromName(a.Name))
                sb.Append(", step key: ").Append(stepKey);
            sb.Append('\n');
            foreach (var r in a.ActivityResultConfig ?? new List<ActivityResultConfigDto>())
            {
                sb.Append("  - ").Append(r.ActivityState).Append(" -> stage ").Append(r.MoveToNextStage ?? "-")
                  .Append(", next: ").Append(string.Join(", ", (r.DefaultActivitiesKeys ?? new List<string>()).Select(ActName)));

                if ((r.NextTemplatesKeys?.Count ?? 0) > 0)
                    sb.Append(", creates documents: ").Append(string.Join(", ", r.NextTemplatesKeys.Select(TemplateName)));
                sb.Append('\n');
            }
        }
        sb.Append("### Entry points\n");
        foreach (var l in export.LeadSettings ?? new List<InquirySourceDto>())
            sb.Append("- lead source ").Append(l.Name).Append(": ").Append(string.Join(", ", (l.DefaultActivitiesKeys ?? new List<string>()).Select(ActName))).Append('\n');
        foreach (var d in export.DealSettings ?? new List<DealSettingDto>())
            sb.Append("- manual entry ").Append(d.Name).Append(" (stage ").Append(d.DealStage).Append("): ").Append(ActName(d.DefaultActivityKey)).Append('\n');
        sb.Append(StageCriteria.CriteriaOutlineSection(export.StageCriteria,
            k => (export.Products ?? new List<ProductSettingsDto>()).FirstOrDefault(p => p.Key == k)?.Name));
        return sb.ToString();
    }

    private static string Price(PriceItemDto i)
    {
        var c = System.Globalization.CultureInfo.InvariantCulture;
        return i.PriceItemType switch
        {
            "BAND" => $"{i.From?.ToString("0.##", c)}-{i.To?.ToString("0.##", c)}",
            "CUSTOM" => "custom",
            _ => i.Price.ToString("0.##", c),
        };
    }
}
