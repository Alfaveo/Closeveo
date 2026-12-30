namespace Closeveo;

public static class ProductChatUtils
{
    public const int MaxInputChars = 400_000;

    internal const string WorkingPrefix = "*⏳ ";
    private const string LegacyWorkingPrefix = "*Working on it";

    public static bool IsPlaceholder(string text)
    {
        var t = text ?? "";
        return t.StartsWith(WorkingPrefix, StringComparison.Ordinal) || t.StartsWith(LegacyWorkingPrefix, StringComparison.Ordinal);
    }

    internal static string Placeholder() =>
        WorkingPrefix + Texts.Format(App.Translations.Chat.WorkingOnIt, DateTime.Now.ToString("HH:mm")) + "*";

    public static bool IsFromAssistant(ProductChat message)
    {
        if (message?.UserCreated == null) return false;
        var system = SystemUser();
        return system != null && message.UserCreated.Id == system.Id;
    }

    private static Jetveo.Runtime.Api.Data.BusinessUser SystemUser()
    {
        try { return App.Security.TechnicalUsers.System; }
        catch (Exception ex)
        {
            App.Log.Warning($"ProductChat: the system user is not available ({ex.Message}).");
            return null;
        }
    }

    public static void Answer(AppDatabase db, ProductChat message)
    {
        if (message == null || IsFromAssistant(message) || string.IsNullOrWhiteSpace(message.Text))
            return;

        var analysis = message.Analysis;
        var product = message.Product ?? analysis?.Product;
        var placeholder = AddReply(db, message.Product, analysis, Placeholder());

        string answer;
        try
        {
            answer = analysis != null
                ? AnalysisUtils.AnswerInThread(db, analysis, message)
                : ConfigProposalUtils.Answer(db, product, message).Trim();
        }
        catch (Exception ex)
        {
            App.Log.Warning($"ProductChat: no answer ({ex.GetType().Name}: {ex.Message}).");
            answer = "*" + Texts.Format(App.Translations.Chat.AnswerFailed, ex.Message) + "*";
        }
        UpdateReply(db, placeholder, answer);
    }

    internal static ProductChat AddReply(AppDatabase db, Product product, ProcessAnalysis analysis, string text)
    {
        var reply = db.ProductChatSet.Add(new ProductChat { Product = analysis == null ? product : null, Analysis = analysis, Text = text });
        var system = SystemUser();
        if (system != null) reply.UserCreated = system;
        db.SaveChangesWithoutEventPropagation();
        return reply;
    }

    internal static void UpdateReply(AppDatabase db, ProductChat reply, string text)
    {
        reply.Text = text ?? "";
        db.SaveChangesWithoutEventPropagation();
    }

    internal static string BuildProductContext(AppDatabase db, Product product, ProductChat current, string records = null)
    {
        var sb = new StringBuilder();
        sb.Append(records ?? AnalysisContext.ConfigOutline(db, product)).Append('\n');
        if (product != null)
        {
            var tenant = current?.Tenant ?? product?.Tenant;
            try { sb.Append(ProductKnowledge.KnowledgeSection(db, product, tenant, 60_000, 10_000)).Append('\n'); }
            catch (Exception ex) { App.Log.Warning($"ProductChat: product knowledge not read ({ex.Message})."); }
            sb.Append(DealsSection(db, product, tenant)).Append('\n');
        }
        sb.Append(HistorySection(db, product, current));
        sb.Append("\n## Current question\n").Append((current?.Text ?? "").Trim()).Append('\n');
        var text = sb.ToString();
        return text.Length <= MaxInputChars ? text : text.Substring(0, MaxInputChars);
    }

    internal static string DealsSection(AppDatabase db, Product product, Tenant tenant = null)
    {
        var root = ProductFamilyUtils.Root(product);
        var familyIds = ConfigurationVersions.Family(db, root).Select(p => p.Id).ToList();
        var effectiveTenant = tenant ?? product?.Tenant;
        var deals = Scope.OfTenant(db, effectiveTenant, db.DealSet)
            .Where(d => d.Product != null && familyIds.Contains(d.Product.Id)
                && d.DealStage != DealStage._0NONE && d.DealStage != DealStage._8MERGED)
            .OrderByDescending(d => d.DateCreated).Take(400).ToList();
        var sb = new StringBuilder("## Deals of the product family\n");
        if (deals.Count == 0)
            return sb.Append("(none yet)\n").ToString();
        foreach (var g in deals.GroupBy(d => d.DealStage?.Code ?? "-").OrderBy(g => g.Key))
            sb.Append("- stage ").Append(g.Key).Append(": ").Append(g.Count()).Append(" deal(s), value ")
              .Append(g.Sum(d => d.Value).ToString("0", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("### The latest deals\n");
        foreach (var d in deals.Take(15))
        {
            sb.Append("- ").Append(d.Name).Append(" (").Append(d.DealStage?.Code).Append(", ").Append(d.Product?.Name).Append(')');
            if (!string.IsNullOrWhiteSpace(d.ReasonForLossOrWin)) sb.Append(": ").Append(ProductKnowledge.Shorten(AnalysisRules.StripTags(d.ReasonForLossOrWin), 400));
            sb.Append('\n');
            var summaries = db.ActivitySet.Where(a => a.Deal == d && a.ActivitySummary != null && a.ActivitySummary != "")
                .OrderByDescending(a => a.DateCreated).Take(2).ToList();
            foreach (var a in summaries)
                sb.Append("  - ").Append(a.Name).Append(": ").Append(ProductKnowledge.Shorten(AnalysisRules.StripTags(a.ActivitySummary), 500)).Append('\n');
        }
        return sb.ToString();
    }

    private static string HistorySection(AppDatabase db, Product product, ProductChat current)
    {
        if (product == null) return "";
        var rows = db.ProductChatSet.Where(c => c.Product == product).OrderByDescending(c => c.DateCreated).Take(12).ToList();
        rows.Reverse();
        var sb = new StringBuilder("## Conversation so far\n");
        foreach (var r in rows)
        {
            if (current != null && r.Id == current.Id) continue;
            if (IsPlaceholder(r.Text)) continue;
            sb.Append(IsFromAssistant(r) ? "**Assistant:** " : "**User:** ").Append(ProductKnowledge.Shorten((r.Text ?? "").Trim(), 3000)).Append("\n\n");
        }
        return sb.ToString();
    }
}
