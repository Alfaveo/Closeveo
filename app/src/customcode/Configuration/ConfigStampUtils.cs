namespace Closeveo;

using System.Text.Json;
using System.Text.Json.Serialization;

public static class ConfigStampUtils
{
    public sealed class Part
    {
        [JsonPropertyName("id")] public Guid Id { get; set; }
        [JsonPropertyName("h")] public string Hash { get; set; }
    }

    public sealed class Stamp
    {
        [JsonPropertyName("at")] public DateTime At { get; set; }
        [JsonPropertyName("written")] public DateTime? Written { get; set; }
        [JsonPropertyName("template")] public Part Template { get; set; }
        [JsonPropertyName("input")] public Part Input { get; set; }
        [JsonPropertyName("output")] public Part Output { get; set; }
        [JsonPropertyName("document")] public Part Document { get; set; }
    }

    private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private static Part PartOf(DefaultActivity a) => a == null ? null : new Part { Id = a.Id, Hash = ConfigHash.Of(a) };
    private static Part PartOf(PromptSetting p) => p == null ? null : new Part { Id = p.Id, Hash = ConfigHash.Of(p) };
    private static Part PartOf(DocumentTemplate t) => t == null ? null : new Part { Id = t.Id, Hash = ConfigHash.Of(t) };

    public static Stamp Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<Stamp>(json, Json); }
        catch (JsonException) { return null; }
    }

    private static PromptSetting InputPromptOf(AppDatabase db, Activity activity, DefaultActivity template)
    {
        var own = PromptLookup.Live(template?.InputPrompt);
        if (own != null) return own;
        try { return PromptLookup.ResolveFor(db, activity); }
        catch (Exception) { return null; }
    }

    public static void StampCreated(AppDatabase db, Activity activity)
    {
        try
        {
            var template = activity?.DefaultActivity;
            if (template == null || !string.IsNullOrWhiteSpace(activity.ConfigStamp)) return;
            activity.ConfigStamp = JsonSerializer.Serialize(new Stamp
            {
                At = DateTime.Now,
                Template = PartOf(template),
                Input = PartOf(InputPromptOf(db, activity, template)),
                Output = PartOf(PromptLookup.Live(template.OutputPrompt)),
                Document = PartOf(template.DocumentTemplate),
            }, Json);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"ConfigStamp: '{activity?.Name}' was not stamped at birth ({ex.Message}).");
        }
    }

    public static void StampWritten(AppDatabase db, Activity activity)
    {
        try
        {
            var template = activity?.DefaultActivity;
            if (template == null) return;
            var stamp = Parse(activity.ConfigStamp) ?? new Stamp { At = activity.DateCreated, Template = PartOf(template), Document = PartOf(template.DocumentTemplate) };
            stamp.Written = DateTime.Now;
            stamp.Input = PartOf(InputPromptOf(db, activity, template));
            stamp.Output = PartOf(PromptLookup.Live(template.OutputPrompt));
            activity.ConfigStamp = JsonSerializer.Serialize(stamp, Json);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"ConfigStamp: '{activity?.Name}' was not stamped at the write ({ex.Message}).");
        }
    }

    internal static void StampDocument(GeneratedDocument document, DocumentTemplate template, DocumentFill.Settings settings)
    {
        try
        {
            if (document == null) return;
            document.ConfigStamp = JsonSerializer.Serialize(new Stamp
            {
                At = DateTime.Now,
                Input = PartOf(settings?.BriefPrompt),
                Output = PartOf(settings?.FillPrompt),
                Document = PartOf(template),
            }, Json);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"ConfigStamp: document '{document?.Name}' was not stamped ({ex.Message}).");
        }
    }

    public static string Describe(AppDatabase db, string stampJson)
    {
        var stamp = Parse(stampJson);
        if (stamp == null) return null;
        var lines = new List<string>();
        var templateEntity = stamp.Template == null ? null : db.DefaultActivitySet.FirstOrDefault(a => a.Id == stamp.Template.Id);
        var root = ConfigurationVersions.RootOf(templateEntity?.Product);

        void Line(string label, Part part, string name, string currentHash)
        {
            if (part == null) return;
            var at = ConfigurationVersions.VersionOf(db, root, part.Id, part.Hash);
            var text = $"{label} {name ?? "(" + App.Translations.Configuration.StampDeleted + ")"}" + (at != null ? " " + Texts.Format(App.Translations.Configuration.StampInVersion, at.Number) : "");
            if (currentHash == null) text += " - " + App.Translations.Configuration.StampNoLongerExists;
            else if (currentHash != part.Hash)
            {
                var now = ConfigurationVersions.VersionOf(db, root, part.Id, currentHash);
                text += " - " + (now != null ? Texts.Format(App.Translations.Configuration.StampChangedNow, now.Number) : App.Translations.Configuration.StampChanged);
            }
            lines.Add(text);
        }

        Line(App.Translations.Configuration.StampTemplate, stamp.Template, templateEntity?.Name, ConfigHash.Of(templateEntity));
        if (stamp.Input != null)
        {
            var p = db.PromptSettingSet.FirstOrDefault(x => x.Id == stamp.Input.Id);
            Line(App.Translations.Configuration.StampTextPrompt, stamp.Input, p?.Name, ConfigHash.Of(p));
        }
        if (stamp.Output != null)
        {
            var p = db.PromptSettingSet.FirstOrDefault(x => x.Id == stamp.Output.Id);
            Line(App.Translations.Configuration.StampOutputPrompt, stamp.Output, p?.Name, ConfigHash.Of(p));
        }
        if (stamp.Document != null)
        {
            var t = db.DocumentTemplateSet.FirstOrDefault(x => x.Id == stamp.Document.Id);
            Line(App.Translations.Configuration.StampDocumentTemplate, stamp.Document, t?.Name, ConfigHash.Of(t));
        }
        var when = (stamp.Written ?? stamp.At).ToString("d. M. yyyy H:mm", System.Globalization.CultureInfo.InvariantCulture);
        return Texts.Format(stamp.Written.HasValue ? App.Translations.Configuration.StampWrittenFrom : App.Translations.Configuration.StampCreatedFrom, when, string.Join("; ", lines));
    }
}
