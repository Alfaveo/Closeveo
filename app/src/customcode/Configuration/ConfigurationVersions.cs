namespace Closeveo;

using System.Text.Json;

public static class ConfigurationVersions
{
    public const string SourceBaseline = "BASELINE";
    public const string SourceImport = "IMPORT";
    public const string SourceApply = "APPLY";
    public const string SourceManual = "MANUAL";
    public const string SourceRestore = "RESTORE";
    public const string SourceGenerator = "GENERATOR";

    public sealed class Record
    {
        public string Kind { get; set; }
        public string Name { get; set; }
        public string Hash { get; set; }
    }

    public sealed class Manifest
    {
        public Dictionary<string, Record> Records { get; set; } = new Dictionary<string, Record>();
        public string Hash => ConfigHash.Hash(Records.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => r.Key + ":" + r.Value.Hash).ToArray());
    }

    public static Product RootOf(Product product) => product == null ? null : ProductFamilyUtils.Root(product);

    public static List<Product> Family(AppDatabase db, Product root)
    {
        if (root == null) return new List<Product>();
        var ids = FamilyIds(db, root);
        var yes = true;
        return db.ProductSet.Where(p => ids.Contains(p.Id) == yes).ToList();
    }

    private static List<Guid> FamilyIds(AppDatabase db, Product root)
    {
        var ids = new HashSet<Guid> { root.Id };
        var level = new List<Guid> { root.Id };
        for (var depth = 1; depth < ProductFamilyUtils.MaxDepth && level.Count > 0; depth++)
        {
            var parents = level;
            level = db.ProductSet.Where(p => p.ParentProduct != null && parents.Contains(p.ParentProduct.Id)).Select(p => p.Id).ToList()
                .Where(ids.Add).ToList();
        }
        return ids.ToList();
    }

    public static Manifest LiveManifest(AppDatabase db, Product root)
    {
        var m = new Manifest();
        var family = Family(db, root);
        var ids = family.Select(p => p.Id).ToList();
        var yes = true;
        void Add(string kind, Guid id, string name, string hash) => m.Records[id.ToString()] = new Record { Kind = kind, Name = name, Hash = hash };

        var tiers = db.PriceTierSet.Where(t => ids.Contains(t.Product.Id) == yes).ToList();
        var tierIds = tiers.Select(t => t.Id).ToList();
        var items = db.PriceItemSet.Where(i => tierIds.Contains(i.PriceTier.Id) == yes).ToList();
        foreach (var p in family)
            Add("product", p.Id, p.Name, ConfigHash.Of(p, tiers.Where(t => t.Product?.Id == p.Id), items));

        LoadActivities(db, ids);
        var acts = db.DefaultActivitySet.Where(a => (a.Product != null && ids.Contains(a.Product.Id)) == yes).ToList();
        foreach (var a in acts)
            Add("activity", a.Id, a.Name, ConfigHash.Of(a));

        var templateIds = acts.Where(a => a.DocumentTemplate != null).Select(a => a.DocumentTemplate.Id)
            .Concat(acts.SelectMany(a => a.ActivityRules ?? Enumerable.Empty<ActivityRules>())
                .SelectMany(r => r.NextTemplates ?? Enumerable.Empty<DocumentTemplate>())
                .Where(t => t != null).Select(t => t.Id))
            .Distinct().ToList();
        LoadTemplates(db, ids, templateIds);
        var templates = db.DocumentTemplateSet.Where(t => ((t.Product != null && ids.Contains(t.Product.Id)) || templateIds.Contains(t.Id)) == yes).ToList();
        var promptIds = acts.SelectMany(a => new[] { a.InputPrompt?.Id, a.OutputPrompt?.Id })
            .Concat(templates.SelectMany(t => new[] { t.FillPrompt?.Id, t.BriefPrompt?.Id }))
            .Where(x => x.HasValue).Select(x => x.Value).Distinct().ToList();
        foreach (var p in db.PromptSettingSet.Where(p => ((p.Product != null && ids.Contains(p.Product.Id)) || promptIds.Contains(p.Id)) == yes).ToList())
            Add("prompt", p.Id, p.Name, ConfigHash.Of(p));
        foreach (var t in templates)
            Add("template", t.Id, t.Name, ConfigHash.Of(t));

        LoadEntryPoints(db, ids);
        foreach (var l in db.InquirySourceSet.Where(l => (l.Product != null && ids.Contains(l.Product.Id)) == yes).ToList())
            Add("lead", l.Id, l.Name, ConfigHash.Of(l));
        foreach (var d in db.DealSettingSet.Where(d => (d.Product != null && ids.Contains(d.Product.Id)) == yes).ToList())
            Add("deal", d.Id, d.Name, ConfigHash.Of(d));
        foreach (var c in Scope.OfTenant(db, root.Tenant, db.StageCriterionSet).Where(c => ids.Contains(c.Product.Id) == yes).ToList())
            Add("criterion", c.Id, c.Name, ConfigHash.Of(c));
        return m;
    }

    private static void LoadActivities(AppDatabase db, List<Guid> ids) =>
        db.DefaultActivitySet.Where(a => a.Product != null && ids.Contains(a.Product.Id))
            .Include(a => a.InputPrompt).Include(a => a.OutputPrompt).Include(a => a.DocumentTemplate).Include(a => a.ImplicitAfterType)
            .Include(a => a.ActivityRules).ThenInclude(r => r.NextActivities)
            .Include(a => a.ActivityRules).ThenInclude(r => r.NextTemplates)
            .AsSplitQuery().ToList();

    private static void LoadTemplates(AppDatabase db, List<Guid> ids, List<Guid> templateIds) =>
        db.DocumentTemplateSet.Where(t => (t.Product != null && ids.Contains(t.Product.Id)) || templateIds.Contains(t.Id))
            .Include(t => t.Product).Include(t => t.FillPrompt).Include(t => t.BriefPrompt)
            .Include(t => t.DocumentRules).ThenInclude(r => r.NextActivities)
            .Include(t => t.DocumentRules).ThenInclude(r => r.NextTemplates)
            .AsSplitQuery().ToList();

    private static void LoadEntryPoints(AppDatabase db, List<Guid> ids)
    {
        db.InquirySourceSet.Where(l => l.Product != null && ids.Contains(l.Product.Id)).Include(l => l.DefaultActivities).AsSplitQuery().ToList();
        db.DealSettingSet.Where(d => d.Product != null && ids.Contains(d.Product.Id)).Include(d => d.DefaultActivity).ToList();
    }

    public static Manifest ManifestOf(ConfigurationVersion v)
    {
        if (string.IsNullOrWhiteSpace(v?.Manifest)) return new Manifest();
        try { return JsonSerializer.Deserialize<Manifest>(v.Manifest) ?? new Manifest(); }
        catch (JsonException) { return new Manifest(); }
    }

    public static ConfigurationVersion Latest(AppDatabase db, Product root) =>
        root == null ? null : db.ConfigurationVersionSet.Where(v => v.Product == root).OrderByDescending(v => v.Number).FirstOrDefault();

    public static ConfigurationVersion Capture(AppDatabase db, Product product, string source, string note = null,
        ProcessAnalysis analysis = null, bool force = false)
    {
        var root = RootOf(product);
        if (root == null) return null;
        var live = LiveManifest(db, root);
        var latest = Latest(db, root);
        if (!force && latest != null && latest.Hash == live.Hash)
            return latest;

        string snapshot = "";
        try
        {
            var export = YamlExportUtils.BuildExportForProduct(db, root.Id);
            if (export != null) snapshot = YamlExportUtils.SerializeToYaml(export);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"ConfigurationVersions: the snapshot of '{root.Name}' could not be exported ({ex.Message}); the version keeps its manifest only.");
        }

        var version = db.ConfigurationVersionSet.Add(new ConfigurationVersion
        {
            Product = root,
            Number = (latest?.Number ?? 0) + 1,
            Hash = live.Hash,
            Manifest = JsonSerializer.Serialize(live),
            Snapshot = snapshot,
            Source = latest == null && source == SourceManual ? SourceBaseline : source,
            Note = note ?? "",
            Analysis = analysis,
        });
        db.SaveChangesWithoutEventPropagation();
        lock (Checked) Checked[root.Id] = DateTime.UtcNow;
        App.Log.Info($"ConfigurationVersions: '{root.Name}' v{version.Number} ({version.Source}){(string.IsNullOrEmpty(note) ? "" : " - " + note)}.");
        return version;
    }

    public static void CaptureChanged(AppDatabase db, IEnumerable<Product> products, string source, string note)
    {
        foreach (var root in (products ?? Enumerable.Empty<Product>()).Where(p => p != null).Select(RootOf).Where(r => r != null)
                     .GroupBy(r => r.Id).Select(g => g.First()))
        {
            try { Capture(db, root, source, note); }
            catch (Exception ex) { App.Log.Warning($"ConfigurationVersions: '{root.Name}' was not captured after {source} ({ex.Message})."); }
        }
    }

    private static readonly Dictionary<Guid, DateTime> Checked = new Dictionary<Guid, DateTime>();
    public static readonly TimeSpan EnsureEvery = TimeSpan.FromMinutes(5);

    public static ConfigurationVersion EnsureCurrent(AppDatabase db, Product product)
    {
        var root = RootOf(product);
        if (root == null) return null;
        lock (Checked)
        {
            if (Checked.TryGetValue(root.Id, out var at) && DateTime.UtcNow - at < EnsureEvery)
                return Latest(db, root);
            Checked[root.Id] = DateTime.UtcNow;
        }
        return Capture(db, root, SourceManual, "changes made in the application");
    }

    internal static void ForgetChecks() { lock (Checked) Checked.Clear(); }

    public static string CaptureAllChanged(AppDatabase db)
    {
        var roots = db.ProductSet.Where(p => p.ParentProduct == null).ToList();
        var captured = new List<string>();
        foreach (var root in roots)
        {
            try
            {
                var before = Latest(db, root);
                var now = Capture(db, root, SourceManual, "changes made in the application");
                if (now != null && (before == null || now.Id != before.Id))
                    captured.Add($"{root.Name} v{now.Number}");
            }
            catch (Exception ex)
            {
                App.Log.Warning($"ConfigurationVersions: '{root.Name}' was not captured ({ex.Message}).");
            }
        }
        return captured.Count == 0 ? $"{roots.Count} product families, no change" : "captured " + string.Join(", ", captured);
    }

    public sealed class Change
    {
        public string Kind;
        public string Name;
        public string What;
    }

    public static List<Change> Diff(Manifest from, Manifest to)
    {
        var changes = new List<Change>();
        foreach (var (id, r) in to.Records)
        {
            if (!from.Records.TryGetValue(id, out var old)) changes.Add(new Change { Kind = r.Kind, Name = r.Name, What = "added" });
            else if (old.Hash != r.Hash) changes.Add(new Change { Kind = r.Kind, Name = r.Name, What = "changed" });
        }
        foreach (var (id, r) in from.Records)
            if (!to.Records.ContainsKey(id)) changes.Add(new Change { Kind = r.Kind, Name = r.Name, What = "removed" });
        return changes;
    }

    public static ConfigurationVersion VersionOf(AppDatabase db, Product root, Guid recordId, string hash)
    {
        if (root == null || string.IsNullOrEmpty(hash)) return null;
        var key = recordId.ToString();
        foreach (var v in db.ConfigurationVersionSet.Where(v => v.Product == root).OrderBy(v => v.Number).ToList())
            if (ManifestOf(v).Records.TryGetValue(key, out var r) && r.Hash == hash)
                return v;
        return null;
    }

    public static CommandResult Restore(AppDatabase db, ConfigurationVersion version)
    {
        if (version == null) return new CommandResult(false, App.Translations.Configuration.Version);
        if (string.IsNullOrWhiteSpace(version.Snapshot))
            return new CommandResult(false, Texts.Format(App.Translations.Configuration.VHasSnapshotRestore, version.Number));
        var root = version.Product;
        var import = SettingsImportOrchestrator.Run(db, version.Snapshot,
            new SettingsImportOrchestrator.Options { FileName = $"v{version.Number}", TargetTenant = root.Tenant, Validate = false, CaptureVersion = false });
        if (!import.Ok)
            return new CommandResult(false, Texts.Format(App.Translations.Configuration.VCouldRestored, version.Number, import.Message));

        var keep = ManifestOf(version).Records.Keys.ToHashSet();
        var live = LiveManifest(db, root);

        var family = Family(db, root).Select(p => p.Id).ToHashSet();
        bool Own(Product p) => p != null && family.Contains(p.Id);
        var archived = 0;
        foreach (var (id, r) in live.Records.Where(x => !keep.Contains(x.Key)))
        {
            var guid = Guid.Parse(id);
            switch (r.Kind)
            {
                case "activity": { var a = db.DefaultActivitySet.FirstOrDefault(x => x.Id == guid); if (a != null && !a.Archived) { a.Archived = true; archived++; } break; }
                case "prompt": { var p = db.PromptSettingSet.FirstOrDefault(x => x.Id == guid); if (p != null && !p.Archived && Own(p.Product)) { p.Archived = true; archived++; } break; }
                case "template": { var t = db.DocumentTemplateSet.FirstOrDefault(x => x.Id == guid); if (t != null && !t.Archived && Own(t.Product)) { t.Archived = true; archived++; } break; }
                case "lead": { var l = db.InquirySourceSet.FirstOrDefault(x => x.Id == guid); if (l != null && !l.Archived) { l.Archived = true; archived++; } break; }
                case "deal": { var d = db.DealSettingSet.FirstOrDefault(x => x.Id == guid); if (d != null && !d.Archived) { d.Archived = true; archived++; } break; }
                case "criterion": { var c = db.StageCriterionSet.FirstOrDefault(x => x.Id == guid); if (c != null && !c.Archived) { c.Archived = true; archived++; } break; }
            }
        }
        db.SaveChanges();
        var restored = Capture(db, root, SourceRestore, $"restored v{version.Number}", force: true);
        return new CommandResult(true, Texts.Format(App.Translations.Configuration.VersionRestored, version.Number, restored?.Number) + (archived > 0 ? "; " + Texts.Format(App.Translations.Configuration.VersionArchived, archived) : "."));
    }

    public static string SourceLabel(string source) => (source ?? "").ToUpperInvariant() switch
    {
        SourceBaseline => App.Translations.Versions.SourceBaseline,
        SourceImport => App.Translations.Versions.SourceImport,
        SourceApply => App.Translations.Versions.SourceApply,
        SourceManual => App.Translations.Versions.SourceManual,
        SourceRestore => App.Translations.Versions.SourceRestore,
        SourceGenerator => App.Translations.Versions.SourceGenerator,
        _ => (source ?? "").ToLowerInvariant(),
    };

    static string WhatLabel(string what) => what switch
    {
        "added" => App.Translations.Versions.WhatAdded,
        "changed" => App.Translations.Versions.WhatChanged,
        "removed" => App.Translations.Versions.WhatRemoved,
        _ => what,
    };

    static string KindLabel(string kind) => kind switch
    {
        "product" => App.Translations.Versions.KindProduct,
        "activity" => App.Translations.Versions.KindActivity,
        "prompt" => App.Translations.Versions.KindPrompt,
        "template" => App.Translations.Versions.KindTemplate,
        "lead" => App.Translations.Versions.KindInquirySource,
        "deal" => App.Translations.Versions.KindDeal,
        "criterion" => App.Translations.Versions.KindCriterion,
        _ => kind,
    };

    static string ChangeText(Change c) => $"{WhatLabel(c.What)} {KindLabel(c.Kind)} {c.Name}";

    public static string VersionHtml(AppDatabase db, ConfigurationVersion version)
    {
        if (version == null) return "";
        var sb = new StringBuilder();
        sb.Append("<p>").Append(Texts.Format(FactSheet.Enc(App.Translations.Versions.VersionOf), $"<strong>v{version.Number}</strong>", $"<strong>{FactSheet.Enc(version.Product?.Name)}</strong>")).Append(", ")
          .Append(FactSheet.Enc(SourceLabel(version.Source))).Append(", ")
          .Append(version.DateCreated.ToString("d. M. yyyy H:mm", System.Globalization.CultureInfo.InvariantCulture))
          .Append(version.Analysis != null ? FactSheet.Enc(Texts.Format(App.Translations.Versions.FromAnalysis, version.Analysis.Name)) : "").Append(".</p>");
        var previous = db.ConfigurationVersionSet.Where(v => v.Product == version.Product && v.Number < version.Number)
            .OrderByDescending(v => v.Number).FirstOrDefault();
        var manifest = ManifestOf(version);
        if (previous == null)
            sb.Append("<p>").Append(FactSheet.Enc(Texts.Format(App.Translations.Versions.FirstVersion, manifest.Records.Count))).Append("</p>");
        else
        {
            var changes = Diff(ManifestOf(previous), manifest);
            sb.Append("<p>").Append(FactSheet.Enc(Texts.Format(App.Translations.Versions.AgainstPrevious, previous.Number)) + " ").Append(FactSheet.Enc(changes.Count == 0 ? App.Translations.Versions.NoChange : Texts.Format(App.Translations.Versions.ChangeCount, changes.Count))).Append(".</p>");
            if (changes.Count > 0)
            {
                sb.Append("<ul>");
                foreach (var c in changes.OrderBy(c => c.Kind).ThenBy(c => c.Name).Take(60))
                    sb.Append("<li>").Append(FactSheet.Enc($"{WhatLabel(c.What)}: {KindLabel(c.Kind)} {c.Name}")).Append("</li>");
                sb.Append("</ul>");
            }
        }
        if (string.IsNullOrWhiteSpace(version.Snapshot))
            sb.Append("<p style=\"color:#c62828\">").Append(FactSheet.Enc(App.Translations.Versions.NoSnapshot)).Append("</p>");
        return sb.ToString();
    }

    public static string Html(AppDatabase db, Product product)
    {
        var root = RootOf(product);
        if (root == null) return "";
        var latest = Latest(db, root);
        var live = LiveManifest(db, root);
        var sb = new StringBuilder();
        if (latest == null)
            return "<p>" + Texts.Format(FactSheet.Enc(App.Translations.Versions.NoVersionYet), $"<strong>{FactSheet.Enc(root.Name)}</strong>", live.Records.Count) + "</p>";
        sb.Append("<p>").Append(Texts.Format(FactSheet.Enc(App.Translations.Versions.CurrentVersion), $"<strong>{FactSheet.Enc(root.Name)}</strong>", $"<strong>v{latest.Number}</strong>")).Append(" ")
          .Append($"({FactSheet.Enc(SourceLabel(latest.Source))}, {latest.DateCreated.ToString("d. M. yyyy H:mm", System.Globalization.CultureInfo.InvariantCulture)}).</p>");
        var pending = latest.Hash == live.Hash ? new List<Change>() : Diff(ManifestOf(latest), live);
        if (pending.Count > 0)
            sb.Append("<p style=\"color:#b26a00\">").Append(FactSheet.Enc(Texts.Format(App.Translations.Versions.PendingChanges, latest.Number)) + " ").Append(FactSheet.Enc(string.Join("; ",
                pending.Take(20).Select(ChangeText)))).Append(pending.Count > 20 ? " " + FactSheet.Enc(Texts.Format(App.Translations.Versions.AndMore, pending.Count - 20)) : "")
              .Append(FactSheet.Enc(App.Translations.Versions.PendingHint)).Append("</p>");
        var previous = db.ConfigurationVersionSet.Where(v => v.Product == root && v.Number < latest.Number).OrderByDescending(v => v.Number).FirstOrDefault();
        if (previous != null)
        {
            var changes = Diff(ManifestOf(previous), ManifestOf(latest));
            if (changes.Count > 0)
                sb.Append("<p>").Append(FactSheet.Enc(Texts.Format(App.Translations.Versions.Against, latest.Number, previous.Number)) + " ").Append(FactSheet.Enc(string.Join("; ",
                    changes.Take(20).Select(ChangeText)))).Append(changes.Count > 20 ? " " + FactSheet.Enc(Texts.Format(App.Translations.Versions.AndMore, changes.Count - 20)) : "").Append(".</p>");
        }
        return sb.ToString();
    }
}
