namespace Closeveo;

using System.Diagnostics;

public static class DocumentReader
{

    public const int MaxBytes = 20 * 1024 * 1024;

    private static readonly Dictionary<string, string> ModelTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = "application/pdf",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
    };

    internal const string Contract = @"OUTPUT FORMAT - STRICT. The whole content of the document as Markdown, in its reading order and its
language: headings as #, lists as -, tables as Markdown tables, one ""[page N]"" line before each page of a multi-page
document. What cannot be read is written as [illegible]. Nothing else: no introduction, no summary, no code fence.";

    internal static Func<byte[], string, string, string> ReadOverride = null;

    public static bool ReadsWithModel(string fileName) => ModelTypes.ContainsKey(FileUtils.SafeExtension(fileName));

    public static bool CanRead(string fileName) => FileUtils.CanExtract(fileName) || ReadsWithModel(fileName);

    public static string UnreadableReason(string fileName) => CanRead(fileName) ? null : FileUtils.UnreadableReason(fileName);

    public static string EmptyReason(string fileName) =>
        ReadsWithModel(fileName) ? $"[{FileUtils.SafeExtension(fileName)} attachment - the model could not read it (see the log)]" : "[the content could not be read]";

    public static string Text(AppDatabase db, Attachment attachment, Product product = null)
    {
        if (attachment == null)
            return null;
        if (FileUtils.CanExtract(attachment.Name))
            return FileUtils.AttachmentText(attachment);
        if (!ReadsWithModel(attachment.Name))
            return null;
        try
        {
            if (attachment.File?.HasAnyRevision() != true)
                return null;
            var revision = attachment.File.GetLatestRevision();
            var stored = StoredText(attachment, revision.RevisionNumber);
            if (stored != null)
                return stored;
            var text = Read(db, revision.Content, revision.FileName ?? attachment.Name, product);
            if (text != null)
                Store(db, attachment, revision.RevisionNumber, text);
            return text;
        }
        catch (Exception ex)
        {
            App.Log.Warning($"DocumentReader: '{attachment.Name}' was not read ({ex.GetType().Name}: {ex.Message}).");
            return null;
        }
    }

    internal static string StoredText(Attachment attachment, long revision) =>
        revision > 0 && attachment.ReadRevision == revision && !string.IsNullOrWhiteSpace(attachment.ReadText) ? attachment.ReadText : null;

    private static void Store(AppDatabase db, Attachment attachment, long revision, string text)
    {
        attachment.ReadText = text;
        attachment.ReadRevision = revision;
        try { db.SaveChangesWithoutEventPropagation(); }
        catch (Exception ex) { App.Log.Warning($"DocumentReader: the text of '{attachment.Name}' was read but not saved ({ex.Message}) - the next use reads it again."); }
    }

    public static string Read(AppDatabase db, byte[] content, string fileName, Product product)
    {
        if (content == null || content.Length == 0)
            return null;
        if (!ModelTypes.TryGetValue(FileUtils.SafeExtension(fileName), out var mime))
            throw new BusinessException(Texts.Format(App.Translations.Documents.FormatModelReads, fileName));
        if (content.Length > MaxBytes)
            throw new BusinessException(Texts.Format(App.Translations.Documents.HasMbModelReadsFiles, fileName, content.Length / 1048576.0, MaxBytes / 1048576));
        return Read(db, PromptLookup.Require(db, DefaultPromptFor.DOCUMENT_READ, product, "reading a document"), content, fileName, mime);
    }

    internal static string Read(AppDatabase db, PromptSetting setting, byte[] content, string fileName, string mime)
    {
        var system = (setting.Prompt ?? "").Trim() + "\n\n" + Contract;
        var spec = AiService.ResolveSpec(setting);
        string text;
        try
        {
            text = Call(db, spec, content, mime, fileName, system);
        }
        catch (AiGatewayException ex) when (ex.Kind != AiGatewayErrorKind.ContentFiltered && spec?.Backup != null && AiService.IsFallbackWorthy(ex))
        {
            App.Log.Warning($"DocumentReader: '{fileName}' failed on {AiService.Describe(spec)} ({ex.Kind}) - the backup model {AiService.Describe(spec.Backup)} reads it.");
            text = Call(db, spec.Backup, content, mime, fileName, system);
        }
        text = (text ?? "").Replace("\r", "").Trim();
        if (text.StartsWith("```"))
            text = System.Text.RegularExpressions.Regex.Replace(text, @"^```[a-zA-Z]*\s*|\s*```$", "").Trim();
        if (text.Length == 0)
            return null;
        return text.Length <= FileUtils.MaxCharsPerFile ? text
            : text.Substring(0, FileUtils.MaxCharsPerFile) + "\n[… the document continues, cut at " + FileUtils.MaxCharsPerFile + " characters]";
    }

    private static string Call(AppDatabase db, AiService.ModelSpec spec, byte[] content, string mime, string fileName, string system)
    {
        if (ReadOverride != null)
            return ReadOverride(content, mime, system);

        var model = AiGatewayClient.ModelOf(spec);
        var effort = string.IsNullOrWhiteSpace(spec.Thinking) ? "low" : spec.Thinking;
        var stats = new AiService.CallStats { Provider = AiGatewayClient.ProviderOf(model), Model = model, Thinking = effort, EffectiveThinking = effort };
        AiService.CurrentCall.Value = stats;
        var watch = Stopwatch.StartNew();
        using var costLabel = AiCostLedger.Label("Document reading");
        var aiLog = db.AILogSet.Add(new AILog { Name = $"[document] {fileName} ({content.Length} B, {mime})", Prompt = system });
        try
        {
            var r = AiGatewayClient.ChatAsync(new AiGatewayClient.ChatRequest
            {
                Model = model,
                SystemPrompt = system,
                UserContent = new[] { AiGatewayClient.ContentPart.File(content, mime, fileName) },
                MaxTokens = spec.MaxTokens > 0 ? spec.MaxTokens : 32000,
                Temperature = spec.Temperature ?? 0.1,
                ReasoningEffort = effort,
                Tags = AiGatewayClient.Tags(spec.Source, model, "document"),
                ThrowOnTruncation = false,
                LowEffortOnRetry = true,
            }).GetAwaiter().GetResult();
            if (AiGatewayClient.IsRefusal(r))
                throw new AiGatewayException($"The model refused to read the document (finish_reason={r.FinishReason ?? "n/a"}, model={model}).")
                { Kind = AiGatewayErrorKind.ContentFiltered, Model = model, ErrorCode = r.FinishReason };
            aiLog.Result = r.Text;
            stats.ElapsedMs = watch.ElapsedMilliseconds;
            stats.InputTokens ??= r.InputTokens;
            stats.OutputTokens ??= r.OutputTokens;
            stats.Cost ??= r.Cost;
            stats.FinishReason ??= r.FinishReason;
            AiService.LastCallStats = stats;
            EngineQueue.RecordModelCall(db, stats, failed: false, error: null, context: AiAlerts.Context);
            if (AiGatewayClient.ClassifyFinish(r.FinishReason, r.Text) == AiGatewayClient.FinishOutcome.Truncated)
                App.Log.Warning($"DocumentReader: '{fileName}' hit the output ceiling - the text is cut.");
            return r.Text;
        }
        catch (Exception ex)
        {
            stats.ElapsedMs = watch.ElapsedMilliseconds;
            AiService.LastCallStats = stats;
            EngineQueue.RecordModelCall(db, stats, failed: true, error: $"{ex.GetType().Name}: {ex.Message}", context: AiAlerts.Context);
            aiLog.Result = $"[FAILED] {ex.GetType().Name}: {ex.Message}";
            try { db.SaveChangesWithoutEventPropagation(); }
            catch (Exception saveEx) { App.Log.Warning($"DocumentReader: could not persist the failed AILog entry: {saveEx.Message}"); }
            AiAlerts.Report(db, ex, model);
            throw;
        }
    }
}
