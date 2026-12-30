namespace Closeveo;

public static class AnalysisRules
{
    public const string KindInitial = "INITIAL";
    public const string KindReview = "REVIEW";

    public static bool IsOpen(ProcessAnalysis a) =>
        a != null && (a.Status == AnalysisStatus.DRAFT || a.Status == AnalysisStatus.QUESTIONS || a.Status == AnalysisStatus.BRIEF);

    public static string WhyNotAskQuestions(ProcessAnalysis a) =>
        a == null ? "No analysis." : IsOpen(a) ? null : $"The analysis is {StatusName(a)} - questions are asked before the brief is approved.";

    public static string WhyNotGenerateBrief(ProcessAnalysis a) =>
        a == null ? "No analysis." : IsOpen(a) ? null : $"The analysis is {StatusName(a)} - an approved brief is never rewritten.";

    public static string WhyNotApprove(ProcessAnalysis a, bool mayApprove)
    {
        if (a == null) return "No analysis.";
        if (a.Status != AnalysisStatus.BRIEF) return "Only a brief can be approved - generate or write the brief first.";
        if (string.IsNullOrWhiteSpace(StripTags(a.Brief))) return "The brief is empty.";
        if (!mayApprove) return "Approving a brief needs the right to change the configuration (Configurations).";
        return null;
    }

    public static string WhyNotCancel(ProcessAnalysis a) =>
        a == null ? "No analysis." : IsOpen(a) || a.Status == AnalysisStatus.APPROVED ? null : $"The analysis is {StatusName(a)}.";

    public static bool CanPropose(ProcessAnalysis a) => a != null && a.Status == AnalysisStatus.APPROVED;

    internal static string StatusName(ProcessAnalysis a) => a?.Status?.Code?.ToLowerInvariant() ?? "without a status";

    internal static string StripTags(string html) =>
        string.IsNullOrWhiteSpace(html) ? "" : System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", " ").Trim();
}
