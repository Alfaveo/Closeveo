namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public static class ActivityAi
{

    internal static void RunAiTracked(AppDatabase db, Activity activity, Action work,
        [System.Runtime.CompilerServices.CallerMemberName] string operation = null)
        => RunAiTracked<object>(db, activity, () => { work(); return null; }, operation);

    internal static T RunAiTracked<T>(AppDatabase db, Activity activity, Func<T> work,
        [System.Runtime.CompilerServices.CallerMemberName] string operation = null)
    {
        if (activity == null)
            return work();

        var run = EngineQueue.BeginInlineAi(db, activity, operation);

        activity.AiStart = DateTime.Now;
        activity.AiStop = null;
        StampSave(db, activity, "AiStart");

        var previousContext = AiAlerts.Context;
        AiAlerts.Context = activity.Name;
        var failed = true;
        string error = null;
        try
        {
            var result = work();
            failed = false;
            return result;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            throw;
        }
        finally
        {

            AiAlerts.Context = previousContext;

            activity.AiStop = DateTime.Now;
            EngineQueue.EndInlineAi(run, failed, error);
            if (failed)
                StampSave(db, activity, "AiStop");
        }
    }

    private static void StampSave(AppDatabase db, Activity activity, string what)
    {
        if (db == null || activity == null)
            return;
        try
        {
            db.SaveChangesWithoutEventPropagation();
        }
        catch (Exception ex)
        {
            App.Log.Warning($"ActivityAi: {what} of activity '{activity.Name}' was not saved ({ex.Message}). "
                + "The engine run row carries the outcome.");
        }
    }

    internal static string BuildActivityInput(AppDatabase db, Activity activity) =>
        $"Transcript:\n{ActivityEvidence.CallEvidence(db, activity)}\n\nSummary:\n{ActivityEvidence.SummaryOf(db, activity)}";

    internal static string RunPromptTracked(AppDatabase db, Activity activity, PromptSetting setting,
        string input, string systemSuffix = null, string purpose = null)
        => RunAiTracked(db, activity, () => RunPrompt(db, setting,
            CrmNames.ContextBlock(db, activity) + input, systemSuffix, purpose));

    internal static string RunPrompt(AppDatabase db, PromptSetting setting, string input,
        string systemSuffix = null, string purpose = null)
    {
        if (setting == null || string.IsNullOrWhiteSpace(setting.Prompt))
            throw new BusinessException(setting == null
                ? Texts.Format(App.Translations.Activities.NoPromptConfigured, purpose ?? App.Translations.Activities.ThisAiCall)
                : Texts.Format(App.Translations.Activities.PromptHasNoText, purpose ?? App.Translations.Activities.ThisAiCall, setting.Name));

        var systemPrompt = setting.Prompt;
        if (!string.IsNullOrWhiteSpace(systemSuffix))
            systemPrompt += "\n\n" + systemSuffix;

        using (AiCostLedger.Label(setting.Name))
            return AiService.Run(db, AiService.ResolveSpec(setting), systemPrompt, input);
    }
}
