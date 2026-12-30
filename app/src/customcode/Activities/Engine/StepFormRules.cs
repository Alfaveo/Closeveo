namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

public static class StepFormRules
{

    public static bool IsStep(DefaultActivity da) => !StepRunner.IsPlainActivity(da);

    public static bool ShowsInputSource(DefaultActivity da) => IsStep(da);

    public static bool ShowsDocument(DefaultActivity da) => Op(da) == StepOperation.DOCUMENT_FILL;

    public static bool ShowsOutputPrompt(DefaultActivity da) => IsStep(da);

    public static bool ShowsInputPrompt(DefaultActivity da) => InputPromptRuns(da);

    public static bool ShowsEditMode(DefaultActivity da) =>
        ShowsInputPrompt(da) && da?.InputPrompt != null && Op(da) != StepOperation.DOCUMENT_FILL;

    public static IEnumerable<StepOperation> OperationOptions(StepOperation current) =>
        StepOperation.AllEntries.Where(x => x == current || (!x.Code.StartsWith("DELETE") && x != StepOperation.DOCUMENT_FILL));

    public static string DocumentStepNotice(DefaultActivity da) =>
        ShowsDocument(da) ? App.Translations.Documents.StepIsDocumentStep : null;

    public static bool ShowsStepOnly(DefaultActivity da) => IsStep(da);

    public static bool InputPromptRuns(DefaultActivity da)
    {
        if (da == null)
            return false;

        return InputPromptRuns(da.Type, Op(da));
    }

    public static bool IsStep(StepOperation op) => op != null && op != StepOperation.NONE;

    public static bool ShowsInputSource(StepOperation op) => IsStep(op) && !ShowsDocument(op);

    public static bool ShowsOutputPrompt(StepOperation op) => IsStep(op) && !ShowsDocument(op);

    public static bool ShowsStepOnly(StepOperation op) => IsStep(op);

    public static bool ShowsDocument(StepOperation op) => op == StepOperation.DOCUMENT_FILL;

    public static bool ShowsInputPrompt(ActivityType type, StepOperation op) => InputPromptRuns(type, op) && !ShowsDocument(op);

    public static bool InputPromptRuns(ActivityType type, StepOperation op)
        => op != StepOperation.DOCUMENT_FILL
            && (type == ActivityType.PhoneCall
                || type == ActivityType.Meeting
                || type == ActivityType.Task
                || type == ActivityType.OutgoingEmail);

    public static bool ShowsEditMode(ActivityType type, StepOperation op, PromptSetting inputPrompt)
        => InputPromptRuns(type, op) && inputPrompt != null && op != StepOperation.DOCUMENT_FILL;

    public static string Explain(DefaultActivity da)
    {
        var op = Op(da) ?? StepOperation.NONE;
        var parts = new List<string>();

        parts.Add(string.IsNullOrWhiteSpace(op.Description) ? op.Name : op.Description);

        parts.Add(IsStep(da)
            ? App.Translations.Engine.FormOutputSummary
            : App.Translations.Engine.FormNothingWritten);

        parts.Add(Texts.Format(App.Translations.Engine.FormAi, DescribeAi(da)));

        return string.Join("\n", parts);
    }

    private static string DescribeAi(DefaultActivity da)
    {
        var runs = new List<string>();

        if (InputPromptRuns(da) && da?.InputPrompt != null)
            runs.Add(da.PersonalizeByEdits ? App.Translations.Engine.FormInputPromptEdits : App.Translations.Engine.FormInputPrompt);

        var hasOutputPrompt = IsStep(da) && da?.OutputPrompt != null;
        if (hasOutputPrompt)
            runs.Add(App.Translations.Engine.FormOutputPrompt);

        if (runs.Count == 0)
            return App.Translations.Engine.FormNoPrompt;

        return string.Join("; ", runs) + ".";
    }

    public static bool HasConfigurationWarning(DefaultActivity da) => ConfigurationWarning(da) != null;

    public static string ConfigurationWarning(DefaultActivity da)
    {
        if (da == null)
            return null;

        var notice = DocumentStepNotice(da);
        if (notice != null)
            return notice;

        var problems = new List<string>();

        try
        {
            var engine = IsStep(da) ? StepRunner.ConfigurationError(da) : null;
            if (!string.IsNullOrWhiteSpace(engine))
                problems.Add(engine);
        }
        catch (Exception ex)
        {
            problems.Add(Texts.Format(App.Translations.Engine.ConfigurationCouldChecked, ex.Message));
        }

        problems.AddRange(HiddenSettingWarnings(da));

        var subject = SubjectPlaceholderError(da.EmailSubject);
        if (subject != null)
            problems.Add(subject);

        return problems.Count == 0 ? null : string.Join("\n", problems);
    }

    internal static IEnumerable<string> HiddenSettingWarnings(DefaultActivity da)
    {
        if (da == null)
            yield break;

        var source = da?.StepInputSource;
        if (!ShowsInputSource(da) && source != null && source != StepInputSource.NONE)
            yield return Texts.Format(App.Translations.Engine.FormStepInputIgnored, source.Name);

        if (!ShowsStepOnly(da) && da.AutoComplete)
            yield return App.Translations.Engine.FormAutoCompleteIgnored;

        var template = da?.DocumentTemplate;
        if (!ShowsDocument(da) && template != null)
            yield return Texts.Format(App.Translations.Engine.FormDocumentTemplateIgnored, template.Name);

        var outputPrompt = da?.OutputPrompt;
        if (!ShowsOutputPrompt(da) && outputPrompt != null)
            yield return Texts.Format(App.Translations.Engine.FormOutputPromptIgnored, outputPrompt.Name);

        var inputPrompt = da?.InputPrompt;
        if (!ShowsInputPrompt(da) && inputPrompt != null)
            yield return Texts.Format(App.Translations.Engine.FormInputPromptIgnored, inputPrompt.Name, da?.Type?.Name ?? "-");

        if (da.PersonalizeByEdits && (inputPrompt == null || !InputPromptRuns(da)))
            yield return App.Translations.Engine.FormEditsWithoutPrompt;
    }

    private static readonly Regex BracketPlaceholder = new Regex(@"\[[^\[\]{}]{1,60}\]", RegexOptions.Compiled);

    internal static string SubjectPlaceholderError(string subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return null;

        var match = BracketPlaceholder.Match(subject);
        if (!match.Success)
            return null;

        return Texts.Format(App.Translations.Engine.FormSubjectPlaceholder, match.Value);
    }

    private static StepOperation Op(DefaultActivity da) => da?.StepOperation;

}
