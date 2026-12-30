namespace Closeveo;

public static class AnalysisAutopilot
{

    public const string QueueName = "AI studio autopilot";
    public const string StepRecordings = "recordings";
    public const string StepDocuments = "documents";
    public const string StepResearch = "research";
    public const string StepBrief = "brief";
    public const string StepGenerate = "generate";

    public const string StarterRootName = "Demo company";

    public const string NoQuestions = "NO_QUESTIONS";

    internal const string QuestionsContract = @"AUTOPILOT. The configuration is set up from these materials without a conversation, unless something
essential is missing. If the materials are enough to write the brief (the open points section of the brief may list
what is unknown), answer exactly " + NoQuestions + @" and nothing else. Otherwise ask ONLY the questions without which
the brief cannot be written at all - at most five, numbered.";

    public sealed class Started
    {
        public ProcessAnalysis Analysis;
        public CommandResult Refusal;
    }

    public static Started Start(AppDatabase db, IBusinessContext ctx, string company, string web, string registrationNumber,
        string transcript, string notes, Currency currency, Product reference, Jetveo.Runtime.Api.Documents.IDocument file)
    {
        if (!Access.Can(ctx, db, Permission.ConfigImport))
            return Refused(Access.Refusal(Permission.ConfigImport));
        if (string.IsNullOrWhiteSpace(company))
            return Refused(App.Translations.Autopilot.AutopilotNeedsCompany);
        reference = ConfigurationVersions.RootOf(reference) ?? StarterRoot(db);
        var missing = MissingPrompts(db);
        if (missing.Count > 0)
            return Refused(Texts.Format(App.Translations.Autopilot.AutopilotMissingPrompts, string.Join(", ", missing)));

        var root = CreateRoot(db, company, currency, reference);
        var analysis = db.ProcessAnalysisSet.Add(new ProcessAnalysis
        {
            Name = Shorten($"{root.Name} - setup", 200),
            Kind = AnalysisRules.KindInitial,
            Status = AnalysisStatus.DRAFT,
            Product = root,
            ReferenceProduct = reference,
            Autopilot = true,
            SourceUrls = (web ?? "").Trim(),
            RegistrationNumber = (registrationNumber ?? "").Trim(),
            Transcript = (transcript ?? "").Replace("\r", "").Trim(),
            Notes = (notes ?? "").Trim(),
            Brief = "",
            Error = "",
        });
        db.SaveChanges();
        if (file != null && file.HasAnyRevision())
            AttachFile(db, analysis, file.GetLatestRevision());
        Enqueue(db, analysis, StepRecordings);
        return new Started { Analysis = analysis };
    }

    private static Started Refused(string why) => new Started { Refusal = new CommandResult(false, why) };

    public static IQueryable<Product> ReferenceRoots(IQueryable<Product> set, AppDatabase db, IBusinessContext ctx)
    {
        return Scope.Products(set, db, ctx).Where(x => x.ParentProduct == null).OrderBy(x => x.Name);
    }

    public static Product StarterRoot(AppDatabase db) =>
        db.ProductSet.Where(p => p.Name == StarterRootName).ToList().FirstOrDefault(p => p.ParentProduct == null);

    public static List<string> MissingPrompts(AppDatabase db)
    {
        var missing = new List<string>();
        foreach (var role in new[] { DefaultPromptFor.ANALYSIS_QUESTIONS, DefaultPromptFor.ANALYSIS_BRIEF, DefaultPromptFor.GEN_PROCESS, DefaultPromptFor.GEN_CONTENT })
            if (PromptLookup.Resolve(db, role, null) == null) missing.Add(role.Code);
        return missing;
    }

    private static void AttachFile(AppDatabase db, ProcessAnalysis analysis, Jetveo.Runtime.Api.Documents.IDocumentRevision revision)
    {
        var name = string.IsNullOrWhiteSpace(revision.FileName) ? "materials" : revision.FileName;
        var attachment = db.AttachmentSet.Add(new Attachment { Name = name, Analysis = analysis, Tenant = analysis.Product?.Tenant });
        db.SaveChanges();
        var id = attachment.Id;
        attachment = db.AttachmentSet.FirstOrDefault(a => a.Id == id) ?? attachment;
        attachment.File.AddRevision(name, revision.Content);
        db.SaveChanges();
    }

    public static CommandResult Continue(AppDatabase db, ProcessAnalysis analysis)
    {
        if (analysis == null || !analysis.Autopilot) return new CommandResult(false, App.Translations.Autopilot.AutopilotNotSetUp);
        if (!AnalysisRules.IsOpen(analysis)) return new CommandResult(false, Texts.Format(App.Translations.Autopilot.AutopilotAnalysisClosed, AnalysisRules.StatusName(analysis)));
        if (IsRunning(db, analysis)) return new CommandResult(false, App.Translations.Autopilot.AutopilotRunning);

        Enqueue(db, analysis, PendingRecordings(db, analysis).Count > 0 ? StepRecordings : StepBrief);
        return new CommandResult(true, App.Translations.Autopilot.AutopilotGoesOn);
    }

    private static void Enqueue(AppDatabase db, ProcessAnalysis analysis, string step) =>
        EngineQueue.Enqueue(db, EngineQueue.KindGenerate, QueueName, payload: $"{analysis.Id}|{step}",
            detail: Shorten($"{analysis.Name}: {step}", 200));

    public static bool IsRunning(AppDatabase db, ProcessAnalysis analysis)
    {
        var prefix = analysis.Id + "|";
        return db.EngineRunSet.Any(r => r.Name == QueueName && r.Payload.StartsWith(prefix)
            && (r.State == EngineQueue.Queued || r.State == EngineQueue.Running || r.State == EngineQueue.Waiting));
    }

    public static string RunQueued(AppDatabase db, EngineRun row)
    {
        var parts = (row?.Payload ?? "").Split('|');
        if (parts.Length < 2 || !Guid.TryParse(parts[0], out var id))
            throw new BusinessException(App.Translations.Analysis.AutopilotRowCarriesAnalysis);
        var analysis = db.ProcessAnalysisSet.FirstOrDefault(a => a.Id == id)
            ?? throw new BusinessException(Texts.Format(App.Translations.Analysis.AnalysisLongerExists, id));
        if (!AnalysisRules.IsOpen(analysis))
            return $"skipped: the analysis is {AnalysisRules.StatusName(analysis)}";

        switch (parts[1])
        {
            case StepRecordings:
                {
                    var done = new List<string>();
                    foreach (var recording in PendingRecordings(db, analysis))
                    {
                        try { TranscribeRecording(db, analysis, recording); done.Add(recording.Name); }
                        catch (Exception ex) { Note(db, analysis, () => App.Translations.Autopilot.AutopilotRecordingFailed, recording.Name, ex.Message); }
                    }
                    Enqueue(db, analysis, StepDocuments);
                    return done.Count == 0 ? "no recording to transcribe" : "transcribed: " + string.Join(", ", done);
                }
            case StepDocuments:
                {

                    var read = new List<string>();
                    foreach (var file in db.AttachmentSet.Where(a => a.Analysis == analysis).ToList().Where(a => DocumentReader.ReadsWithModel(a.Name)))
                    {
                        if (DocumentReader.Text(db, file, analysis.Product) != null) read.Add(file.Name);
                        else Note(db, analysis, () => App.Translations.Autopilot.AutopilotDocumentUnread, file.Name);
                    }
                    Enqueue(db, analysis, StepResearch);
                    return read.Count == 0 ? "no document for the model" : "read: " + string.Join(", ", read);
                }
            case StepResearch:
                {
                    string text;
                    try { text = CompanyResearch.RunForAnalysis(db, analysis); }
                    catch (Exception ex) { text = "failed: " + ex.Message; Note(db, analysis, () => App.Translations.Autopilot.AutopilotResearchFailed, ex.Message); }
                    Enqueue(db, analysis, StepBrief);
                    return "research " + text;
                }
            case StepBrief:
                return RunBrief(db, analysis);
            case StepGenerate:
                {
                    var result = ConfigGenerator.Request(db, analysis);
                    if (!result.IsSuccessfull) { Note(db, analysis, result.Message); throw new BusinessException(result.Message); }
                    return "the generator is running";
                }
            default:
                throw new BusinessException(Texts.Format(App.Translations.Analysis.UnknownAutopilotStep, parts[1]));
        }
    }

    private static string RunBrief(AppDatabase db, ProcessAnalysis analysis)
    {
        var forced = analysis.Status == AnalysisStatus.QUESTIONS;
        if (!forced)
        {
            var questions = AskBlockingQuestions(db, analysis, null);
            if (questions != null)
            {
                ProductChatUtils.AddReply(db, null, analysis, questions);
                analysis.Status = AnalysisStatus.QUESTIONS;
                db.SaveChangesWithoutEventPropagation();
                return "waiting: the materials leave questions open (Questions and answers)";
            }
        }
        var brief = AnalysisUtils.GenerateBrief(db, analysis);
        if (!brief.IsSuccessfull)
            throw new BusinessException(brief.Message);
        Enqueue(db, analysis, StepGenerate);
        return "brief written";
    }

    internal static string AskBlockingQuestions(AppDatabase db, ProcessAnalysis analysis, ProductChat latest)
    {
        var setting = PromptLookup.Require(db, DefaultPromptFor.ANALYSIS_QUESTIONS, analysis.Product, "the questions of a process analysis");
        var input = AnalysisContext.Build(db, analysis, latest);
        if (latest != null)
            input += "\n## The consultant's latest message\n" + (latest.Text ?? "").Trim() + "\n";
        var answer = ActivityAi.RunPrompt(db, setting, input, QuestionsContract, "the questions of a process analysis").Trim();
        return IsNoQuestions(answer) ? null : answer;
    }

    internal static bool IsNoQuestions(string answer) =>
        string.IsNullOrWhiteSpace(answer) || answer.Trim().Trim('`', '*', '.', ' ').Equals(NoQuestions, StringComparison.OrdinalIgnoreCase)
        || (answer.Length < 60 && answer.IndexOf(NoQuestions, StringComparison.OrdinalIgnoreCase) >= 0);

    internal static string AnswerInThread(AppDatabase db, ProcessAnalysis analysis, ProductChat message)
    {
        var questions = AskBlockingQuestions(db, analysis, message);
        if (questions != null)
            return questions;
        if (!IsRunning(db, analysis))
            Enqueue(db, analysis, StepBrief);
        return Texts.In(analysis.Product?.Tenant, () => App.Translations.Autopilot.AutopilotEnough);
    }

    private static void Note(AppDatabase db, ProcessAnalysis analysis, Func<string> pattern, params object[] args) =>
        Note(db, analysis, Texts.In(analysis.Product?.Tenant, pattern, args));

    private static void Note(AppDatabase db, ProcessAnalysis analysis, string text)
    {
        App.Log.Warning($"AnalysisAutopilot '{analysis.Name}': {text}");
        analysis.Error = ((analysis.Error ?? "") + "\n" + text).Trim();
        try { db.SaveChangesWithoutEventPropagation(); } catch (Exception) { }
    }

    internal static string OnApplied(AppDatabase db, ConfigProposal proposal, AppUser decidedBy)
    {
        var analysis = proposal?.Analysis;
        if (analysis == null || !analysis.Autopilot)
            return null;
        if (analysis.Status == AnalysisStatus.BRIEF)
        {
            analysis.Status = AnalysisStatus.APPROVED;
            analysis.ApprovedAt = DateTime.Now;
            analysis.ApprovedBy = decidedBy;
        }
        var root = ConfigurationVersions.RootOf(proposal.Product);
        var sheet = Facts(db, analysis);
        var written = new List<string>();

        var tenant = root?.Tenant ?? TenantMatch.TenantOf(db);
        var identity = TenantIdentity.Apply(tenant, TenantIdentity.Planned(tenant, sheet));
        if (identity.Count > 0) written.Add("tenant: " + string.Join(", ", identity));

        var colours = BrandStyle.ParseColours(sheet.Value("brand_colors"));
        var css = root?.ProductCSSFile;
        if (colours.Count > 0 && css != null && css.HasAnyRevision())
        {
            try
            {
                var revision = css.GetLatestRevision();
                var text = Encoding.UTF8.GetString(revision.Content);
                if (BrandStyle.HasBrandColours(text))
                {
                    css.AddRevision(string.IsNullOrWhiteSpace(revision.FileName) ? "product.css" : revision.FileName,
                        Encoding.UTF8.GetBytes(BrandStyle.WithColours(text, colours)));
                    written.Add("brand colours " + string.Join(" ", colours));
                }
            }
            catch (Exception ex) { App.Log.Warning($"AnalysisAutopilot: the stylesheet of '{root.Name}' was not recoloured ({ex.Message})."); }
        }

        var logoUrl = sheet.Value("logo_url");
        if (logoUrl != null && root?.Logo != null && !root.Logo.HasAnyRevision())
        {
            var logo = HttpFetcher.FetchImage(logoUrl);
            if (logo.Ok)
            {
                root.Logo.AddRevision(BrandStyle.LogoFileName(logo.ContentType), logo.Bytes);
                written.Add("logo");
            }
            else
                App.Log.Info($"AnalysisAutopilot: the logo {logoUrl} was not taken ({logo.Error}).");
        }
        db.SaveChanges();
        return written.Count == 0 ? null : string.Join("; ", written);
    }

    public static FactSheet Facts(AppDatabase db, ProcessAnalysis analysis)
    {
        var report = db.ResearchReportSet.Where(r => r.Analysis == analysis && r.Status == CompanyResearch.StatusDone)
            .OrderByDescending(r => r.DateCreated).FirstOrDefault();
        return FactSheet.FromStored(report?.FactsJson);
    }

    public static string IdentityPreviewHtml(AppDatabase db, ConfigProposal proposal)
    {
        var analysis = proposal?.Analysis;
        if (analysis == null || !analysis.Autopilot)
            return "";
        var root = ConfigurationVersions.RootOf(proposal.Product);
        var sheet = Facts(db, analysis);
        var tenant = root?.Tenant ?? TenantMatch.TenantOf(db);
        var planned = TenantIdentity.Planned(tenant, sheet);
        var colours = BrandStyle.ParseColours(sheet.Value("brand_colors"));
        var logo = sheet.Value("logo_url");
        var sb = new StringBuilder("<div class=\"proposal-identity\" style=\"border-left:3px solid #e9a23b;padding:4px 10px;margin:10px 0\">");
        sb.Append("<p><strong>").Append(FactSheet.Enc(App.Translations.Autopilot.IdentityTitle)).Append("</strong> - ")
          .Append(FactSheet.Enc(analysis.Status == AnalysisStatus.BRIEF ? App.Translations.Autopilot.IdentityWrittenApproves : App.Translations.Autopilot.IdentityWritten))
          .Append("</p><ul>");
        if (planned.Count == 0)
            sb.Append("<li>").Append(FactSheet.Enc(App.Translations.Autopilot.IdentityNothing)).Append("</li>");
        foreach (var c in planned)
            sb.Append("<li>").Append(FactSheet.Enc(Texts.Format(App.Translations.Autopilot.IdentityTenantField, c.Label, c.Value))).Append("</li>");
        sb.Append("<li>").Append(FactSheet.Enc(App.Translations.Autopilot.IdentityColours)).Append(": ");
        if (colours.Count == 0) sb.Append(FactSheet.Enc(App.Translations.Autopilot.IdentityNoColours));
        foreach (var c in colours)
            sb.Append("<span style=\"display:inline-block;width:14px;height:14px;border-radius:3px;vertical-align:middle;margin-right:4px;background:")
              .Append(c).Append("\"></span>").Append(c).Append(' ');
        sb.Append("</li><li>").Append(FactSheet.Enc(App.Translations.Autopilot.IdentityLogo)).Append(": ")
          .Append(FactSheet.Enc(logo == null ? App.Translations.Autopilot.IdentityNoLogo : logo)).Append("</li>");
        var missing = TenantIdentity.Missing(tenant).Where(m => !planned.Any(p => m.StartsWith(p.Label, StringComparison.OrdinalIgnoreCase))).ToList();
        if (missing.Count > 0)
            sb.Append("<li style=\"color:#b26a00\">").Append(FactSheet.Enc(Texts.Format(App.Translations.Autopilot.IdentityMissing, string.Join(", ", missing))))
              .Append("</li>");
        return sb.Append("</ul></div>").ToString();
    }

    public static string ProgressHtml(AppDatabase db, ProcessAnalysis analysis)
    {
        if (analysis == null || !analysis.Autopilot)
            return "";
        var prefix = analysis.Id + "|";
        var rows = db.EngineRunSet.Where(r => r.Name == QueueName && r.Payload.StartsWith(prefix)).OrderByDescending(r => r.DateCreated).Take(1).ToList();
        var last = rows.FirstOrDefault();
        var proposal = db.ConfigProposalSet.Where(p => p.Analysis == analysis).OrderByDescending(p => p.DateCreated).FirstOrDefault();
        var research = db.ResearchReportSet.Where(r => r.Analysis == analysis).OrderByDescending(r => r.DateCreated).FirstOrDefault();
        var steps = new List<(string Name, string State)>
        {
            (App.Translations.Autopilot.ProgressRecordings, PendingRecordings(db, analysis).Count == 0 ? App.Translations.Autopilot.ProgressDone : App.Translations.Autopilot.ProgressWaiting),
            (App.Translations.Autopilot.ProgressDocuments, last == null || last.Payload.EndsWith("|" + StepRecordings) || last.Payload.EndsWith("|" + StepDocuments) ? App.Translations.Autopilot.ProgressWaiting : App.Translations.Autopilot.ProgressDone),
            (App.Translations.Autopilot.ProgressResearch, research == null ? (ResearchConfig.Current().Enabled ? App.Translations.Autopilot.ProgressWaiting : App.Translations.Autopilot.ProgressResearchOff) : research.Status.ToLowerInvariant()),
            (App.Translations.Autopilot.ProgressBrief, analysis.Status == AnalysisStatus.QUESTIONS ? App.Translations.Autopilot.ProgressQuestions
                : string.IsNullOrWhiteSpace(AnalysisRules.StripTags(analysis.Brief)) ? App.Translations.Autopilot.ProgressWaiting : App.Translations.Autopilot.ProgressWritten),
            (App.Translations.Autopilot.ProgressConfiguration, proposal == null ? App.Translations.Autopilot.ProgressWaiting : ConfigProposalUtils.StatusText(proposal.Status)),
        };
        var sb = new StringBuilder("<div style=\"background:#f6f8fa;border-radius:6px;padding:8px 12px;margin:0 0 8px\"><p><strong>Autopilot</strong>");
        if (last != null)
            sb.Append(" · ").Append(FactSheet.Enc(Texts.Format(App.Translations.Autopilot.ProgressLastStep, last.Detail, last.State?.ToLowerInvariant())));
        sb.Append("</p><ol style=\"margin:0\">");
        foreach (var (name, state) in steps)
            sb.Append("<li>").Append(FactSheet.Enc(name)).Append(" - ").Append(FactSheet.Enc(state)).Append("</li>");
        sb.Append("</ol>");
        if (proposal != null && proposal.Status == ConfigProposalUtils.StatusPreview)
            sb.Append("<p>").Append(FactSheet.Enc(App.Translations.Autopilot.ProgressCheck)).Append("</p>");
        return sb.Append("</div>").ToString();
    }

    private static string Shorten(string text, int max) => text.Length <= max ? text : text.Substring(0, max - 3) + "...";

    public static Product CreateRoot(AppDatabase db, string name, Currency currency, Product reference)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new BusinessException(App.Translations.Analysis.CompanyNeedsName);

        var tenant = TenantConfig.AmbientTenant(db);
        var root = db.ProductSet.Add(new Product
        {
            Name = name.Trim(),
            Tenant = tenant,
            Currency = currency == null || currency == Currency.INHERIT ? Currency.CZK : currency,
        });
        db.SaveChanges();

        var css = ReferenceCss(ConfigurationVersions.RootOf(reference));
        if (css != null)
        {
            var id = root.Id;
            root = db.ProductSet.FirstOrDefault(p => p.Id == id) ?? root;
            if (root.ProductCSSFile != null)
            {
                root.ProductCSSFile.AddRevision(css.Value.FileName, css.Value.Content);
                db.SaveChanges();
            }
            else
                App.Log.Warning($"AnalysisAutopilot: the product '{root.Name}' has no stylesheet document; the reference look was not copied.");
        }
        return root;
    }

    private static (string FileName, byte[] Content)? ReferenceCss(Product reference)
    {
        var doc = reference == null ? null : ProductSettings.CssFile(reference);
        if (doc == null) return null;
        try
        {
            var revision = doc.GetLatestRevision();
            return (string.IsNullOrWhiteSpace(revision.FileName) ? "product.css" : revision.FileName, revision.Content);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"AnalysisAutopilot: the stylesheet of '{reference.Name}' could not be read ({ex.Message}).");
            return null;
        }
    }

    public const string TranscriptSuffix = ".transcript.txt";

    public static bool IsRecording(string fileName) => Transcription.AudioMimeFromFileName(fileName) != null;

    public static string TranscriptName(string recordingName) => (recordingName ?? "recording") + TranscriptSuffix;

    public static List<Attachment> PendingRecordings(AppDatabase db, ProcessAnalysis analysis)
    {
        var files = db.AttachmentSet.Where(a => a.Analysis == analysis).ToList();
        var names = files.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return files.Where(f => IsRecording(f.Name) && !names.Contains(TranscriptName(f.Name))).OrderBy(f => f.DateCreated).ToList();
    }

    public static Attachment TranscribeRecording(AppDatabase db, ProcessAnalysis analysis, Attachment recording)
    {
        if (recording?.File == null || !recording.File.HasAnyRevision())
            throw new BusinessException(Texts.Format(App.Translations.Analysis.RecordingHasFile, recording?.Name));
        var prompt = PromptLookup.Require(db, DefaultPromptFor.TRANSCRIPT, analysis.Product, "the transcript of a recording");
        var result = Transcription.TranscribeRecording(db, null, recording.File.GetLatestRevision(), prompt);

        var name = TranscriptName(recording.Name);
        var transcript = db.AttachmentSet.Add(new Attachment
        {
            Name = name,
            Description = Texts.Format(App.Translations.Autopilot.TranscriptOf, recording.Name),
            Analysis = analysis,
            Tenant = recording.Tenant ?? analysis.Product?.Tenant,
        });
        db.SaveChanges();
        var id = transcript.Id;
        transcript = db.AttachmentSet.FirstOrDefault(a => a.Id == id) ?? transcript;
        transcript.File.AddRevision(name, Encoding.UTF8.GetBytes(result.Text.Replace("\r", "")));
        db.SaveChanges();
        return transcript;
    }
}
