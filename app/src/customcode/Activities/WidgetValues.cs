namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

public static class WidgetValues
{

    internal static bool CaptureWidgetValues(AppDatabase db, Activity activity)
    {
        if (activity == null || string.IsNullOrWhiteSpace(activity.Description)) return false;
        if (ActivityUtils.IsCancelled(activity)) return false;
        if (!WidgetGuard.ContainsWidget(activity.Description)) return false;

        var inputs = WidgetGuard.ReadInputValues(activity.Description);
        var outputs = WidgetGuard.ReadOutputValues(activity.Description);
        if (inputs.Count == 0) return false;

        var payload = new
        {

            v = 2,
            at = DateTime.Now.ToString("s"),

            src = WidgetGuard.ReadFields(activity.Description).Any(f => f.FromTranscript && f.Filled)
                ? "widget+transcript"
                : "widget",
            activityKey = activity?.DefaultActivity?.Name ?? "",

            values = ByMetric(inputs, activity, "values"),

            ids = inputs.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal),

            derived = ByMetric(outputs, activity, "derived"),
            derivedIds = outputs.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal),
        };

        var json = System.Text.Json.JsonSerializer.Serialize(payload);
        if (string.Equals(activity.ApiPayload, json, StringComparison.Ordinal))
            return false;

        activity.ApiPayload = json;
        db.SaveChangesWithoutEventPropagation();

        App.Log.Info($"CaptureWidgetValues: '{activity.Name}' — captured {inputs.Count} values: "
            + string.Join(", ", inputs.Select(kv => $"{WidgetGuard.MetricOf(kv.Key)}={kv.Value}")));
        return true;
    }

    private static Dictionary<string, string> ByMetric(
        IReadOnlyDictionary<string, string> byId, Activity activity, string bucket)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in byId)
        {
            var metric = WidgetGuard.MetricOf(kv.Key);
            if (string.IsNullOrWhiteSpace(kv.Value) && result.ContainsKey(metric))
                continue;
            result[metric] = kv.Value;
        }
        return result;
    }

    internal const string WidgetBackfillOutputContract =
        "OUTPUT FORMAT - return ONLY a JSON object mapping field id to value. No prose, no code fence, no explanation. "
        + "A field that was not stated is left out, never guessed.";

    internal static bool BackfillWidgetValuesFromEvidence(AppDatabase db, Activity activity)
    {
        if (activity == null || ActivityUtils.IsCancelled(activity)) return false;
        var widgetEvidence = ActivityEvidence.CallEvidence(db, activity);
        if (string.IsNullOrWhiteSpace(widgetEvidence)) return false;
        if (string.IsNullOrWhiteSpace(activity.Description)) return false;
        if (!WidgetGuard.ContainsWidget(activity.Description)) return false;

        var fields = WidgetGuard.ReadFields(activity.Description);
        var empty = fields.Where(f => !f.Filled).ToList();
        if (empty.Count == 0) return false;

        var inventory = string.Join("\n", empty.Select(f =>
            $"{f.Id} | {(f.IsNumber ? "number" : "text")} | {f.Placeholder}"
            + (string.IsNullOrWhiteSpace(f.BlockLabel) ? "" : $" | context: {f.BlockLabel}")));

        var input = $"Fields to fill:\n{inventory}\n\n"
            + (ActivityEvidence.IsSalesNotes(widgetEvidence)
                ? $"Evidence (rep's written notes, no recording):\n{widgetEvidence}"
                : $"Evidence (call transcript):\n{widgetEvidence}");

        string answer;
        try
        {
            var setting = PromptLookup.Require(db, DefaultPromptFor.WIDGET_BACKFILL, null, "the call-script values from the call");
            answer = ActivityAi.RunAiTracked(db, activity, () =>
                ActivityAi.RunPrompt(db, setting, input, WidgetBackfillOutputContract, "the call-script values from the call"));
        }
        catch (Exception ex)
        {
            App.Log.Error($"BackfillWidgetValuesFromEvidence: '{activity.Name}' — the model call failed ({ex.Message})", ex);
            return false;
        }

        var proposed = ActivityUtils.ParseJsonObject(answer);
        if (proposed == null)
        {
            App.Log.Warning($"BackfillWidgetValuesFromEvidence: '{activity.Name}' — the model did not return a JSON object, "
                + $"the backfill is skipped. The answer started with: {ActivityUtils.Truncate(answer, 160)}");
            return false;
        }

        var byId = new Dictionary<string, string>(StringComparer.Ordinal);
        var rejected = new List<string>();
        foreach (var kv in proposed)
        {
            var field = empty.FirstOrDefault(f => string.Equals(f.Id, kv.Key, StringComparison.Ordinal));
            if (field == null) { rejected.Add($"{kv.Key} (not an empty field of this document)"); continue; }
            if (string.IsNullOrWhiteSpace(kv.Value)) continue;

            var value = System.Text.RegularExpressions.Regex.Replace(kv.Value.Trim(), @"\s+", " ");

            if (field.IsNumber)
            {

                if (!System.Text.RegularExpressions.Regex.IsMatch(value, @"^-?\d+(\.\d{1,4})?$"))
                {
                    rejected.Add($"{kv.Key}='{ActivityUtils.Truncate(value, 40)}' (not a bare number)");
                    continue;
                }

                value = decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture)
                    .ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
            }
            else if (value.Length > WidgetTextValueMaxLength)
            {
                value = value.Substring(0, WidgetTextValueMaxLength).TrimEnd();
            }

            byId[field.Id] = value;
        }

        if (rejected.Count > 0)
            App.Log.Warning($"BackfillWidgetValuesFromEvidence: '{activity.Name}' — discarded {rejected.Count} values: "
                + string.Join("; ", rejected));

        if (byId.Count == 0)
        {
            App.Log.Info($"BackfillWidgetValuesFromEvidence: '{activity.Name}' — the transcript contains none of the "
                + $"{empty.Count} missing values, the blocks stay empty.");
            return false;
        }

        var filled = WidgetGuard.WriteInputValues(activity.Description, byId, out var written, out var skipped);
        if (written == 0)
        {
            App.Log.Info($"BackfillWidgetValuesFromEvidence: '{activity.Name}' — nothing to write "
                + $"({skipped}x the field already had a value).");
            return false;
        }

        activity.Description = filled;

        db.SaveChangesWithoutEventPropagation();

        App.Log.Info($"BackfillWidgetValuesFromEvidence: '{activity.Name}' — backfilled {written} "
            + $"of {empty.Count} unfilled values from the transcript: "
            + string.Join(", ", byId.Select(kv => $"{WidgetGuard.MetricOf(kv.Key)}={kv.Value}"))
            + ". These are values recovered from the transcript, not the rep's own entries; derived outputs "
            + "recalculate once the rep clicks into the block.");

        CaptureWidgetValues(db, activity);
        return true;
    }

    private const int WidgetTextValueMaxLength = 200;
}
