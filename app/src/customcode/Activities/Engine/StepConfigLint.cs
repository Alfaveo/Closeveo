namespace Closeveo;

public static class StepConfigLint
{
    public sealed class Result
    {
        public List<string> Errors { get; } = new List<string>();
        public List<string> Warnings { get; } = new List<string>();
    }

    public static Result Lint(AppDatabase db)
    {
        var result = new Result();
        var templates = db.DefaultActivitySet.ToList();
        var rules = db.ActivityRulesSet.ToList();

        var documentTemplates = db.DocumentTemplateSet.ToList();

        var reachable = new HashSet<Guid>(rules
            .SelectMany(r => r.NextActivities ?? Enumerable.Empty<DefaultActivity>())
            .Concat(documentTemplates
                .SelectMany(t => t.DocumentRules ?? Enumerable.Empty<DocumentRule>())
                .SelectMany(r => r.NextActivities ?? Enumerable.Empty<DefaultActivity>()))
            .Where(t => t != null)
            .Select(t => t.Id));

        foreach (var da in templates.Where(t => !t.Archived))
        {

            try
            {
                LintTemplate(da, reachable, result);
            }
            catch (Exception ex)
            {
                result.Errors.Add(Texts.Format(App.Translations.Engine.LintTemplateUnchecked, SafeName(da), ex.Message));
            }
        }

        try
        {
            foreach (var problem in ApiStepRunner.LintTargets(db, templates.Where(t => !t.Archived)))
                result.Errors.Add(problem);
        }
        catch (Exception ex)
        {
            result.Warnings.Add(Texts.Format(App.Translations.Engine.ApiStepsCouldCheckedAgainst, ex.Message));
        }

        LintDefaultPrompts(db, result);
        LintAiModels(db, result);
        LintProducts(db, result);
        LintHardcodedPrices(templates, documentTemplates, result);
        LintRules(rules, result);

        return result;
    }

    private static void LintTemplate(DefaultActivity da, HashSet<Guid> reachable, Result result)
    {
        var name = da.Name;

        var documentStep = DocumentStepProblem(da);
        if (documentStep != null)
        {
            (documentStep.Value.IsError ? result.Errors : result.Warnings).Add(documentStep.Value.Message);
            return;
        }

        if (!StepRunner.IsPlainActivity(da))
        {
            var configError = StepRunner.ConfigurationError(da);
            if (configError != null)
                result.Errors.Add($"'{name}': {configError}");
        }

        foreach (var (slot, prompt) in new[] { ("Input Prompt", SafeInputPrompt(da)), ("Output Prompt", SafeOutputPrompt(da)) })
            if (prompt != null && prompt.Archived)
                result.Errors.Add(Texts.Format(App.Translations.Engine.ArchivedUsedPickLivePrompt, name, slot, prompt.Name));

        foreach (var hidden in StepFormRules.HiddenSettingWarnings(da))
            result.Warnings.Add($"'{name}': {hidden}");

        var subjectError = StepFormRules.SubjectPlaceholderError(da.EmailSubject);
        if (subjectError != null)
            result.Errors.Add($"'{name}': {subjectError}");

        var unknownTokens = TemplateService.UnknownTokens(da.EmailSubject);
        if (unknownTokens.Count > 0)
            result.Warnings.Add(Texts.Format(App.Translations.Engine.LintUnknownTokens, name, string.Join(", ", unknownTokens.Select(t => "{{" + t + "}}"))));

        if (da.ImplicitStep)
        {
            var afterTypes = da.ImplicitAfterType;
            if (afterTypes == null || afterTypes.Count == 0)
                result.Errors.Add(Texts.Format(App.Translations.Engine.LintImplicitNoType, name));
            else if (afterTypes.Any(t => t?.Id == da.Type?.Id))
                result.Errors.Add(Texts.Format(App.Translations.Engine.LintImplicitOwnType, name));
        }

        if (!StepRunner.IsPlainActivity(da) && !da.ImplicitStep && !reachable.Contains(da.Id))
            result.Warnings.Add(Texts.Format(App.Translations.Engine.LintNoRule, name));
    }

    internal static (bool IsError, string Message)? DocumentStepProblem(DefaultActivity da)
    {
        if (da == null || !StepRunner.IsDocumentStep(da))
            return null;

        var template = da.DocumentTemplate;
        return template == null
            ? (true, Texts.Format(App.Translations.Documents.LintDocumentStepNoTemplate, da.Name))
            : (false, Texts.Format(App.Translations.Documents.LintLiveDocumentStep, da.Name, template.Name));
    }

    private static readonly (DefaultPromptFor Role, System.Func<string> Purpose)[] RequiredGlobalRoles =
    {
        (DefaultPromptFor.TRANSCRIPT, () => App.Translations.Engine.LintPurposeTranscript),
        (DefaultPromptFor.SUMMARY, () => App.Translations.Engine.LintPurposeSummary),
        (DefaultPromptFor.ACTIVITY_CHAT, () => App.Translations.Engine.LintPurposeActivityChat),
        (DefaultPromptFor.DOCUMENT_CHAT, () => App.Translations.Engine.LintPurposeDocumentChat),
        (DefaultPromptFor.DEAL, () => App.Translations.Engine.LintPurposeDeal),
        (DefaultPromptFor.DESCRIPTION, () => App.Translations.Engine.LintPurposeDescription),
        (DefaultPromptFor.EMAILOUT, () => App.Translations.Engine.LintPurposeEmailOut),

        (DefaultPromptFor.LEAD_IDENTITY, () => App.Translations.Engine.LintPurposeInquiryIdentity),
        (DefaultPromptFor.WIDGET_BACKFILL, () => App.Translations.Engine.LintPurposeWidgetBackfill),
        (DefaultPromptFor.NEXT_MEETING_DATE, () => App.Translations.Engine.LintPurposeNextMeetingDate),

        (DefaultPromptFor.NAME_SPELLING, () => App.Translations.Engine.LintPurposeNameSpelling),
        (DefaultPromptFor.TRANSCRIPT_SPEAKERS, () => App.Translations.Engine.LintPurposeTranscriptSpeakers),
        (DefaultPromptFor.TRANSCRIPT_SPELLING, () => App.Translations.Engine.LintPurposeTranscriptSpelling),
        (DefaultPromptFor.NOTES_EVIDENCE, () => App.Translations.Engine.LintPurposeNotesEvidence),
        (DefaultPromptFor.OUTCOME_MEANINGS, () => App.Translations.Engine.LintPurposeOutcomeMeanings),
    };

    private static void LintProducts(AppDatabase db, Result result)
    {
        foreach (var product in db.ProductSet.ToList())
        {
            if (product.ParentProduct == null && product.Currency == Currency.INHERIT)
                result.Errors.Add(Texts.Format(App.Translations.Engine.LintRootCurrency, product.Name));
            if (ProductFamilyUtils.Lineage(product).Count >= ProductFamilyUtils.MaxDepth)
                result.Errors.Add(Texts.Format(App.Translations.Engine.LintTooDeep, product.Name, ProductFamilyUtils.MaxDepth));
        }
    }

    private static void LintDefaultPrompts(AppDatabase db, Result result)
    {

        void RequireGlobal(DefaultPromptFor role, System.Func<string> purpose)
        {
            var present = PromptLookup.HasGlobal(db, role, out var error);
            if (error != null)
                result.Warnings.Add(Texts.Format(App.Translations.Engine.LintDefaultPromptUnchecked, role.Code, error));
            else if (!present)
                result.Errors.Add(PromptLookup.MissingMessage(role, null, purpose()));
        }

        foreach (var (role, purpose) in RequiredGlobalRoles)
            RequireGlobal(role, purpose);

        var transcript = PromptLookup.Resolve(db, DefaultPromptFor.TRANSCRIPT, null);
        if (SpeechTranscript.IsSpeechModel(AiService.SafeAiModel(transcript)?.Model))
            RequireGlobal(DefaultPromptFor.TRANSCRIPT_VOICES, () => App.Translations.Engine.LintPurposeTranscriptVoices);
    }

    private static void LintAiModels(AppDatabase db, Result result)
    {

        List<(Guid Id, string Name, string Model)> models;
        try
        {
            models = db.AIModelSet.Select(x => new { x.Id, x.Name, x.Model }).ToList()
                .Select(x => (x.Id, x.Name, x.Model)).ToList();
        }
        catch (Exception ex)
        {
            result.Warnings.Add(Texts.Format(App.Translations.Engine.LintModelsUnchecked, ex.Message));
            return;
        }

        var claimed = new HashSet<Guid>();
        var usage = new Dictionary<Guid, bool>();
        foreach (var m in models)
        {
            try
            {
                var ids = db.PromptSettingSet.Where(p => !p.Archived && p.AIModel.Id == m.Id).Select(p => p.Id).ToList();
                foreach (var id in ids) claimed.Add(id);
                usage[m.Id] = ids.Count > 0;
            }
            catch
            {
                usage[m.Id] = true;
            }
        }

        try
        {
            var live = db.PromptSettingSet.Where(p => !p.Archived)
                .Select(p => new { p.Id, p.Name, p.Prompt }).ToList();
            foreach (var p in live.Where(p => !string.IsNullOrWhiteSpace(p.Prompt) && !claimed.Contains(p.Id)))
                result.Errors.Add(Texts.Format(App.Translations.Engine.LintPromptNoModel, p.Name));
        }
        catch (Exception ex)
        {
            result.Warnings.Add(Texts.Format(App.Translations.Engine.LintPromptsUnchecked, ex.Message));
        }

        foreach (var m in models)
        {
            var name = (m.Model ?? "").Trim();
            if (AiGatewayClient.IsGatewayModel(name))
                continue;
            var problem = name.Length == 0
                ? Texts.Format(App.Translations.Engine.LintModelEmpty, m.Name)
                : Texts.Format(App.Translations.Engine.LintModelNoPrefix, m.Name, name);
            var fix = App.Translations.Engine.LintModelFix;
            if (usage.TryGetValue(m.Id, out var used) && !used)
                result.Warnings.Add(Texts.Format(App.Translations.Engine.LintModelUnused, problem, fix));
            else
                result.Errors.Add(Texts.Format(App.Translations.Engine.LintModelFails, problem, fix));
        }
    }

    private static void LintHardcodedPrices(List<DefaultActivity> templates, List<DocumentTemplate> documentTemplates, Result result)
    {
        foreach (var t in documentTemplates.Where(t => !t.Archived && !string.IsNullOrWhiteSpace(t.Body)))
        {
            var neutralized = PriceSlots.Fill(t.Body, new List<PriceLine>(),
                PriceRenderOptions.ForCurrency(null), out _);
            var sample = FirstHardcodedAmount(neutralized);
            if (sample != null)
                result.Warnings.Add(Texts.Format(App.Translations.Engine.LintDocAmount, t.Name, sample));
        }

        foreach (var da in templates.Where(t => !t.Archived && !string.IsNullOrWhiteSpace(t.Description)))
        {
            var tokenized = WidgetGuard.Protect(da.Description, out _);
            var sample = FirstHardcodedAmount(tokenized);
            if (sample != null)
                result.Warnings.Add(Texts.Format(App.Translations.Engine.LintScriptAmount, da.Name, sample));
        }
    }

    internal static void LintRules(List<ActivityRules> rules, Result result)
    {
        foreach (var rule in rules)
        {
            DefaultActivity owner;
            owner = rule.DefaultActivity;
            var documents = (rule.NextTemplates ?? Enumerable.Empty<DocumentTemplate>()).Where(t => t != null).ToList();

            if (owner == null)
            {
                result.Warnings.Add(Texts.Format(App.Translations.Engine.LintStrayRule, rule.ActivityState?.Code, string.Join(", ",
                    (rule.NextActivities ?? Enumerable.Empty<DefaultActivity>()).Where(t => t != null).Select(t => t.Name)
                        .Concat(documents.Select(t => t.Name)))));
                continue;
            }
            if (owner.Archived)
                continue;
            var ownerName = owner.Name;
            var ownerProduct = owner.Product;

            foreach (var target in rule.NextActivities ?? Enumerable.Empty<DefaultActivity>())
            {
                if (target == null)
                    continue;
                if (target.Archived)
                    result.Errors.Add(Texts.Format(App.Translations.Engine.LintRuleArchived, ownerName, rule.ActivityState?.Code, target.Name));

                var targetProduct = target.Product;

                if (ProductFamilyUtils.IsOtherBranch(ownerProduct, targetProduct))
                {
                    if (rule.ActivityState == ActivityState.NEXT)
                        result.Warnings.Add(Texts.Format(App.Translations.Engine.LintSiblingNext, ownerName, target.Name, targetProduct.Name, ownerProduct.Name));
                    else
                        result.Errors.Add(Texts.Format(App.Translations.Engine.LintSiblingDropped, ownerName, rule.ActivityState?.Code, target.Name, targetProduct.Name, ownerProduct.Name));
                }

                if (target.Id == owner.Id && !StepRunner.IsPlainActivity(owner))
                    result.Errors.Add(Texts.Format(App.Translations.Engine.LintRuleSelf, ownerName, rule.ActivityState?.Code));
            }

            foreach (var template in documents)
            {
                if (template.Archived)
                    result.Errors.Add(Texts.Format(App.Translations.Documents.LintRuleArchivedDocument, ownerName, rule.ActivityState?.Code, template.Name));

                if (template.ProductSection)
                    result.Warnings.Add(Texts.Format(App.Translations.Documents.LintRuleSectionDocument, ownerName, rule.ActivityState?.Code, template.Name));

                var templateProduct = template.Product;
                if (ProductFamilyUtils.IsOtherBranch(ownerProduct, templateProduct))
                {
                    if (rule.ActivityState == ActivityState.NEXT)
                        result.Warnings.Add(Texts.Format(App.Translations.Documents.LintDocumentSiblingNext, ownerName, template.Name, templateProduct.Name, ownerProduct.Name));
                    else
                        result.Errors.Add(Texts.Format(App.Translations.Documents.LintDocumentSiblingDropped, ownerName, rule.ActivityState?.Code, template.Name, templateProduct.Name, ownerProduct.Name));
                }
            }
        }
    }

    public static Result LintAndLog(AppDatabase db)
    {
        var result = Lint(db);
        foreach (var e in result.Errors)
            App.Log.Warning($"StepConfigLint: {e}");
        foreach (var w in result.Warnings)
            App.Log.Info($"StepConfigLint: {w}");
        if (result.Errors.Count == 0 && result.Warnings.Count == 0)
            App.Log.Info("StepConfigLint: the engine configuration is sound, no dead branches.");
        return result;
    }

    public static string Summarize(Result result, int maxErrors = 10)
    {
        var line = Texts.Format(App.Translations.Engine.LintSummary, result.Errors.Count, result.Warnings.Count);
        if (result.Errors.Count == 0)
            return line;

        var shown = result.Errors.Take(maxErrors).Select(e => " - " + e);
        var more = result.Errors.Count > maxErrors ? "\n - " + Texts.Format(App.Translations.Engine.LintMore, result.Errors.Count - maxErrors) : "";
        return line + "\n" + string.Join("\n", shown) + more;
    }

    private static string SafeName(DefaultActivity da)
    {
        try { return da?.Name ?? "-"; }
        catch (Exception) { return "-"; }
    }

    private static PromptSetting SafeOutputPrompt(DefaultActivity da)
    {
        try { return da?.OutputPrompt; }
        catch (NullReferenceException) { return null; }
    }

    private static PromptSetting SafeInputPrompt(DefaultActivity da)
    {
        try { return da?.InputPrompt; }
        catch (NullReferenceException) { return null; }
    }

    private static readonly System.Text.RegularExpressions.Regex HardcodedAmount =
        new System.Text.RegularExpressions.Regex(
            @"(?:\d[\d\s.,]{0,12}\s*(?:CZK|CZK|EUR|GBP)\b)|(?:[£€]\s?\d[\d\s.,]{0,12})|(?:\d[\d\s.,]{0,12}\s?[€£])",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    private static string FirstHardcodedAmount(string html)
    {
        if (string.IsNullOrEmpty(html))
            return null;

        var plain = html.Replace("&nbsp;", " ").Replace(' ', ' ');
        var m = HardcodedAmount.Match(plain);
        return m.Success ? m.Value.Trim() : null;
    }
}
