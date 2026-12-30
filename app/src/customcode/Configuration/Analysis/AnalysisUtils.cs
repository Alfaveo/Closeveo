namespace Closeveo;

using System.Text.RegularExpressions;

public static class AnalysisUtils
{

    public static readonly string[] BriefSections = { "goal", "product-pricing", "process-steps", "documents", "rules-stages", "open-points" };

    public const string BriefContract = @"OUTPUT FORMAT - STRICT. Answer with HTML only - no Markdown, no <html> or <body>, no code fence.
Exactly six sections, in this order, each one a <section> with its class and an <h2> heading of your wording:
<section class=""brief-goal"">...</section>
<section class=""brief-product-pricing"">...</section>
<section class=""brief-process-steps"">...</section>
<section class=""brief-documents"">...</section>
<section class=""brief-rules-stages"">...</section>
<section class=""brief-open-points"">...</section>
Inside a section use only h2, h3, p, ul, ol, li, table, thead, tbody, tr, th, td, strong and em.";

    public static CommandResult AskQuestions(AppDatabase db, ProcessAnalysis analysis)
    {
        var refused = AnalysisRules.WhyNotAskQuestions(analysis);
        if (refused != null) return new CommandResult(false, refused);

        try
        {
            var setting = PromptLookup.Require(db, DefaultPromptFor.ANALYSIS_QUESTIONS, analysis.Product, "the questions of a process analysis");
            var questions = ActivityAi.RunPrompt(db, setting, AnalysisContext.Build(db, analysis), null, "the questions of a process analysis").Trim();
            ProductChatUtils.AddReply(db, null, analysis, questions);
            analysis.Status = AnalysisStatus.QUESTIONS;
            analysis.Error = "";
            db.SaveChangesWithoutEventPropagation();
            return new CommandResult(true, App.Translations.Analysis.QuestionsQuestionsAnswersTabAnswer);
        }
        catch (Exception ex)
        {
            return Failed(db, analysis, "The questions could not be written", ex);
        }
    }

    public static string AnswerInThread(AppDatabase db, ProcessAnalysis analysis, ProductChat message)
    {
        if (!AnalysisRules.IsOpen(analysis))
            return $"*The analysis is {AnalysisRules.StatusName(analysis)}; the thread is kept as a record and gets no more answers.*";

        if (analysis.Autopilot && analysis.Status == AnalysisStatus.QUESTIONS)
            return AnalysisAutopilot.AnswerInThread(db, analysis, message);
        var setting = PromptLookup.Require(db, DefaultPromptFor.ANALYSIS_QUESTIONS, analysis.Product, "the questions of a process analysis");
        var input = AnalysisContext.Build(db, analysis, message) + "\n## The consultant's latest message\n" + (message.Text ?? "").Trim() + "\n";
        var answer = ActivityAi.RunPrompt(db, setting, input, null, "the questions of a process analysis").Trim();
        if (analysis.Status == AnalysisStatus.DRAFT)
        {
            analysis.Status = AnalysisStatus.QUESTIONS;
            db.SaveChangesWithoutEventPropagation();
        }
        return answer;
    }

    public static CommandResult GenerateBrief(AppDatabase db, ProcessAnalysis analysis)
    {
        var refused = AnalysisRules.WhyNotGenerateBrief(analysis);
        if (refused != null) return new CommandResult(false, refused);

        try
        {
            var setting = PromptLookup.Require(db, DefaultPromptFor.ANALYSIS_BRIEF, analysis.Product, "the brief of a process analysis");
            var raw = ActivityAi.RunPrompt(db, setting, AnalysisContext.Build(db, analysis), BriefContract, "the brief of a process analysis");
            var brief = ParseBrief(raw, out var missing);
            if (brief == null)
                throw new BusinessException(App.Translations.Analysis.AnswerHasNoneBriefS);
            analysis.Brief = brief;
            analysis.Status = AnalysisStatus.BRIEF;
            analysis.Error = missing.Count == 0 ? "" : Texts.Format(App.Translations.Analysis.BriefLacks, string.Join(", ", missing));
            db.SaveChangesWithoutEventPropagation();
            return new CommandResult(true, missing.Count == 0
                ? App.Translations.Analysis.BriefWritten
                : Texts.Format(App.Translations.Analysis.BriefWrittenLacks, string.Join(", ", missing)));
        }
        catch (Exception ex)
        {
            return Failed(db, analysis, "The brief could not be written", ex);
        }
    }

    private static readonly Regex Fence = new Regex(@"^\s*```[a-zA-Z]*\s*|\s*```\s*$", RegexOptions.Compiled);

    internal static string ParseBrief(string raw, out List<string> missing)
    {
        missing = new List<string>();
        var html = Fence.Replace(raw ?? "", "").Trim();
        foreach (var s in BriefSections)
            if (!Regex.IsMatch(html, $@"<section\b[^>]*class\s*=\s*[""'][^""']*\bbrief-{Regex.Escape(s)}\b", RegexOptions.IgnoreCase))
                missing.Add(s);
        if (missing.Count == BriefSections.Length)
            return null;
        return DealImportUtils.SafeHtml(html);
    }

    public static CommandResult Approve(AppDatabase db, ProcessAnalysis analysis, IBusinessContext ctx)
    {
        var refused = AnalysisRules.WhyNotApprove(analysis, Access.Can(ctx, db, Permission.ConfigImport));
        if (refused != null) return new CommandResult(false, refused);
        analysis.Status = AnalysisStatus.APPROVED;
        analysis.ApprovedAt = DateTime.Now;
        analysis.ApprovedBy = ctx?.User == null ? null : db.AppUserSet.FirstOrDefault(u => u.Account == ctx.User);
        analysis.Error = "";
        db.SaveChanges();
        return new CommandResult(true, App.Translations.Analysis.BriefApprovedConfigurationProposalBuilt);
    }

    public static CommandResult Cancel(AppDatabase db, ProcessAnalysis analysis)
    {
        var refused = AnalysisRules.WhyNotCancel(analysis);
        if (refused != null) return new CommandResult(false, refused);
        analysis.Status = AnalysisStatus.CANCELLED;
        db.SaveChanges();
        return new CommandResult(true, App.Translations.Analysis.AnalysisCancelled);
    }

    private static CommandResult Failed(AppDatabase db, ProcessAnalysis analysis, string what, Exception ex)
    {
        App.Log.Warning($"Analysis '{analysis?.Name}': {what} ({ex.GetType().Name}: {ex.Message}).");
        if (analysis != null)
        {
            analysis.Error = $"{what}: {ex.Message}";
            try { db.SaveChangesWithoutEventPropagation(); } catch (Exception) { }
        }
        return new CommandResult(false, $"{what}: {ex.Message}");
    }

    public static string BriefHtml(ProcessAnalysis analysis)
    {
        if (analysis == null) return "";
        var sb = new StringBuilder();
        if (analysis.Status == AnalysisStatus.APPROVED || analysis.Status == AnalysisStatus.APPLIED)
            sb.Append("<p style=\"color:#2e7d32\">").Append(FactSheet.Enc(App.Translations.Analysis.BriefApprovedAt))
              .Append(analysis.ApprovedAt.HasValue ? " " + analysis.ApprovedAt.Value.ToString("d. M. yyyy H:mm", System.Globalization.CultureInfo.InvariantCulture) : "")
              .Append(analysis.ApprovedBy != null ? " " + FactSheet.Enc(Texts.Format(App.Translations.Analysis.BriefApprovedBy, analysis.ApprovedBy.Name)) : "").Append(".</p>");
        if (!string.IsNullOrWhiteSpace(analysis.Error))
            sb.Append("<p style=\"color:#c62828\">").Append(FactSheet.Enc(analysis.Error)).Append("</p>");
        if (string.IsNullOrWhiteSpace(AnalysisRules.StripTags(analysis.Brief)))
            sb.Append("<p>").Append(FactSheet.Enc(App.Translations.Analysis.NoBriefYet)).Append("</p>");
        return sb.ToString();
    }
}
