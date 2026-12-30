namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

public static class ApiStepRunner
{
    public const string Scheme = "erp://";

    [ThreadStatic]
    private static bool confirmedThisRun;

    public static bool IsApiStep(DefaultActivity da) => !StepRunner.IsPlainActivity(da) && da.StepOperation == StepOperation.API_CALL;

    public static (string Target, string Operation)? Parse(string apiUrl)
    {
        var url = (apiUrl ?? "").Trim();
        if (!url.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
            return null;
        var rest = url.Substring(Scheme.Length).Trim('/');
        var slash = rest.IndexOf('/');
        if (slash <= 0 || slash == rest.Length - 1)
            return null;
        return (rest.Substring(0, slash).Trim(), rest.Substring(slash + 1).Trim().ToLowerInvariant());
    }

    public static string OperationOf(DefaultActivity da) => Parse(da?.ApiUrl)?.Operation;
    public static string TargetCodeOf(DefaultActivity da) => Parse(da?.ApiUrl)?.Target;

    public static string ConfigurationError(DefaultActivity da)
    {
        var parsed = Parse(da?.ApiUrl);
        if (parsed == null)
            return Texts.Format(App.Translations.Engine.ApiNeedsUrl, Scheme, da?.ApiUrl ?? "");
        if (!ErpOperations.IsKnown(parsed.Value.Operation))
            return Texts.Format(App.Translations.Engine.ApiUnknownOperation, parsed.Value.Operation, string.Join(", ", ErpOperations.All));
        var options = ErpOperations.Options.Validate(da?.ApiPayload);
        if (options != null)
            return Texts.Format(App.Translations.Engine.ApiOptionsInvalid, options);
        if (ErpOperations.RootOf(parsed.Value.Operation) == "product" && da?.Product == null)
            return Texts.Format(App.Translations.Engine.ApiNeedsProduct, parsed.Value.Operation);
        return null;
    }

    public static List<string> LintTargets(AppDatabase db, IEnumerable<DefaultActivity> templates)
    {
        var problems = new List<string>();
        foreach (var da in templates.Where(IsApiStep))
        {
            var parsed = Parse(da.ApiUrl);
            if (parsed == null)
                continue;
            var (code, operation) = parsed.Value;
            var auto = string.Equals(code, ErpTargets.Auto, StringComparison.OrdinalIgnoreCase);
            ErpTargetSpec target;
            try
            {
                target = auto ? (da.Product != null ? ErpTargets.ForProduct(db, da.Product) : null)
                    : ErpTargets.IsDeliveryApp(code) ? ErpTargets.ByCode(db, code) ?? ErpTargets.All(db).FirstOrDefault(t => t.Enabled && ErpTargets.IsDeliveryApp(t.Adapter))
                    : ErpTargets.ByCode(db, code);
            }
            catch (Exception ex)
            {
                problems.Add(Texts.Format(App.Translations.Engine.ErpTargetCouldRead, da.Name, ex.Message));
                continue;
            }
            if (!auto && target == null)
            {
                problems.Add(Texts.Format(App.Translations.Engine.ApiCallNamesErpTarget, da.Name, code));
                continue;
            }
            if (target == null)
                continue;
            var needs = ErpOperations.Needs(operation);
            if (needs != ErpCapabilities.None && !target.Can(needs))
                problems.Add(Texts.Format(App.Translations.Engine.ApiCallNeedsButTarget, da.Name, operation, ErpAdapters.DescribeCapabilities(needs), target.Label));
        }
        return problems;
    }

    public sealed class RunResult
    {
        public StepRunner.StepOutcome Outcome;
        public string Message = "";
    }

    public static RunResult Run(AppDatabase db, Activity activity, DefaultActivity da)
    {
        var parsed = Parse(da.ApiUrl);
        if (parsed == null)
            return Fail(db, activity, ConfigurationError(da));
        var (code, operation) = parsed.Value;
        var deal = activity.Deal;
        if (deal == null)
            return Fail(db, activity, App.Translations.Engine.ApiStepHasDealRun);
        var options = ErpOperations.Options.Parse(da.ApiPayload);

        ErpTargetSpec target;
        var auto = string.Equals(code, ErpTargets.Auto, StringComparison.OrdinalIgnoreCase);
        try
        {
            target = ErpTargets.Resolve(db, code, deal);
        }
        catch (BusinessException ex)
        {
            return Fail(db, activity, ex.Message);
        }

        if (!auto && target == null && ErpTargets.IsDeliveryApp(code) && operation == ErpOperations.ProjectCreate)
            return Fail(db, activity, App.Translations.Engine.StepAsksMakejProjectBut);
        if (!auto && target == null && ErpTargets.IsDeliveryApp(code))
        {

            string skip;
            try { skip = ErpApplications.Build(db, deal, DateTime.Today).SkipReason; }
            catch (BusinessException ex) { return Fail(db, activity, ex.Message); }
            if (skip == null)
                return Fail(db, activity, App.Translations.Engine.DealNeedsApplicationMakejBut);
            Write(db, activity, da, JsonSerializer.Serialize(new { skipped = true, operation, reason = skip }), notice: skip, complete: true);
            return new RunResult { Outcome = StepRunner.StepOutcome.Skipped, Message = skip };
        }
        if (!auto && target == null)
            return Fail(db, activity, Texts.Format(App.Translations.Engine.ApiCallNamesErpTarget2, code));

        var rootKind = ErpOperations.RootOf(operation);
        object root = rootKind == "company" ? deal.Company : rootKind == "product" ? (object)(da.Product ?? deal.Product) : rootKind == "activity" ? activity : deal;

        if (target == null)
        {

            var why = ErpOperations.Preview(db, null, operation, root, options);
            Write(db, activity, da, JsonSerializer.Serialize(new { skipped = true, operation, reason = why }), notice: why, complete: true);
            return new RunResult { Outcome = StepRunner.StepOutcome.Skipped, Message = why };
        }

        if (options.Confirm && !confirmedThisRun)
        {
            var preview = ErpOperations.Preview(db, target, operation, root, options);
            Write(db, activity, da, preview, notice: Texts.Format(App.Translations.Engine.ApiWaitingConfirmation, preview), complete: false);
            return new RunResult { Outcome = StepRunner.StepOutcome.Skipped, Message = App.Translations.Engine.WaitingPersonSConfirmationConfirm };
        }

        var result = ErpOperations.Execute(db, target, operation, root, options, activity);
        if (result.RetryLater)
        {
            activity.WaitingForPreviousActivity = true;
            activity.ErrorMessage = result.Message + " " + App.Translations.Engine.EngineRetries;
            db.SaveChangesWithoutEventPropagation();
            return new RunResult { Outcome = StepRunner.StepOutcome.RetryLater, Message = result.Message };
        }
        if (!result.Success)
            return Fail(db, activity, result.Message);

        var summary = string.IsNullOrEmpty(result.Summary) ? JsonSerializer.Serialize(new { operation, target = target.Code, message = result.Message, skipped = result.Skipped, alreadyDone = result.AlreadyDone }) : result.Summary;
        Write(db, activity, da, summary, notice: result.Skipped ? result.Message : null, complete: true);
        return new RunResult { Outcome = result.Skipped ? StepRunner.StepOutcome.Skipped : StepRunner.StepOutcome.Completed, Message = result.Message };
    }

    public static StepRunner.StepResult Confirm(AppDatabase db, Activity activity)
    {
        if (activity == null)
            return StepRunner.StepResult.Failed(App.Translations.Engine.ThereActivity);
        var da = activity.DefaultActivity;
        if (!IsApiStep(da))
            return StepRunner.StepResult.NotAStep(App.Translations.Engine.ApiNotApiStep);
        if (activity.ActivityState != ActivityState.NEW)
            return StepRunner.StepResult.Skipped(Texts.Format(App.Translations.Engine.StepNewHasAlreadyRun, activity.ActivityState?.Code));
        confirmedThisRun = true;
        try
        {
            var result = StepRunner.Run(db, activity, force: true);
            if (result.Outcome == StepRunner.StepOutcome.RetryLater)
                EngineQueue.EnqueueStep(db, activity, force: true);
            return result;
        }
        finally
        {
            confirmedThisRun = false;
        }
    }

    private static void Write(AppDatabase db, Activity activity, DefaultActivity da, string summary, string notice, bool complete)
    {
        activity.ActivitySummary = summary ?? "";
        activity.WaitingForPreviousActivity = false;
        activity.ErrorMessage = string.IsNullOrEmpty(notice) ? "" : $"{ActivityStatus.NoticeMarker} {notice}";
        if (complete && da != null && da.AutoComplete && activity.ActivityState != ActivityState.CLOSE && activity.CanChangeState(ActivityState.CLOSE))
            activity.ActivityState = ActivityState.CLOSE;

        db.SaveChanges();
    }

    private static RunResult Fail(AppDatabase db, Activity activity, string message)
    {
        activity.WaitingForPreviousActivity = false;
        activity.ErrorMessage = message ?? App.Translations.Engine.ApiStepFailed;
        db.SaveChangesWithoutEventPropagation();
        return new RunResult { Outcome = StepRunner.StepOutcome.Failed, Message = message };
    }
}
