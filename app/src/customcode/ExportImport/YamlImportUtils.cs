namespace Closeveo;

public static class YamlImportUtils
{

    internal static Action<string> LogDebug = m => App.Log.Debug(m);
    internal static Action<string> LogInfo = m => App.Log.Info(m);
    internal static Action<string> LogWarning = m => App.Log.Warning(m);

    internal static DocumentType ResolveDocumentType(AppDatabase db, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var name = value.Trim();
        var existing = db.DocumentTypeSet.ToList()
            .FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
            return existing;

        var created = db.DocumentTypeSet.Add(new DocumentType { Name = name });
        LogInfo($"DocumentType '{name}' created (import seed).");
        return created;
    }

    internal static Action<string, Exception> LogError =
        (m, e) => { if (e == null) App.Log.Error(m); else App.Log.Error(m, e); };

    public static Product ImportSingleProduct(AppDatabase db, ProductSettingsDto dto, Dictionary<string, PromptSetting> promptByKey, out bool isNew)
    {

        Product existing = null;
        if (dto.Id.HasValue)
            existing = In(db, db.ProductSet).FirstOrDefault(p => p.Id == dto.Id.Value);
        if (existing == null && Guid.TryParse(dto.Key, out var id))
            existing = In(db, db.ProductSet).FirstOrDefault(p => p.Id == id);
        if (existing == null)
            existing = In(db, db.ProductSet).FirstOrDefault(p => p.Name == dto.Name);

        isNew = existing == null;

        var product = existing ?? db.ProductSet.Add(new Product { Tenant = TenantRun.Ambient(db) });

        product.Name = dto.Name ?? "";

        if (!string.IsNullOrWhiteSpace(dto.Currency))
        {
            var currency = Currency.AllEntries.FirstOrDefault(x => x.Code == dto.Currency);
            if (currency != null)
                product.Currency = currency;
            else
                LogWarning($"Product '{dto.Name}': unknown currency '{dto.Currency}', left unchanged.");
        }

        if (dto.RepPicksPriceItems.HasValue)
            product.RepPicksPriceItems = dto.RepPicksPriceItems.Value;

        if (!string.IsNullOrWhiteSpace(dto.OtherProcessProduct))
        {
            var placement = ProductPlacement.AllEntries.FirstOrDefault(x => x.Code == dto.OtherProcessProduct);
            if (placement != null)
                product.OtherProcessProduct = placement;
            else
                LogWarning($"Product '{dto.Name}': unknown otherProcessProduct '{dto.OtherProcessProduct}', left unchanged.");
        }

        SetIfResolved(promptByKey, dto.DealSummaryPromptKey, dto.Name, "DealSummaryPrompt",
            p => product.DealSummaryPrompt = p);

        if (dto.ErpTarget != null)
        {
            if (string.IsNullOrWhiteSpace(dto.ErpTarget))
                product.ErpTarget = null;
            else
            {
                var code = dto.ErpTarget.Trim();
                var target = In(db, db.ErpTargetSet).ToList().FirstOrDefault(t => string.Equals((t.Code ?? "").Trim(), code, StringComparison.OrdinalIgnoreCase));
                if (target != null)
                    product.ErpTarget = target;
                else if (!string.Equals(code, ErpTargets.DefaultCode, StringComparison.OrdinalIgnoreCase))
                    LogWarning($"Product '{dto.Name}': unknown ERP target '{dto.ErpTarget}' - create it on the ERP Targets page first; left unchanged.");
            }
        }

        if (dto.DeliveryApp != null)
        {
            if (ErpDelivery.IsApp(dto.DeliveryApp) || string.IsNullOrWhiteSpace(dto.DeliveryApp))
            {

                product.DeliveredIn = ErpDelivery.AppEntry(dto.DeliveryApp);
            }
            else
                LogWarning($"Product '{dto.Name}': unknown DeliveryApp '{dto.DeliveryApp}' (NONE, MAKEJ), left unchanged.");
        }

        if (!string.IsNullOrWhiteSpace(dto.ProductCSSFileContent))
        {
            var fileName = string.IsNullOrWhiteSpace(dto.ProductCSSFileName) ? "product.css" : dto.ProductCSSFileName;
            ImportDocumentRevision(db, ref product, isNew, p => p.ProductCSSFile, "stylesheet", "ProductCSSFile",
                fileName, System.Text.Encoding.UTF8.GetBytes(dto.ProductCSSFileContent));
        }
        foreach (var (file, field, label, propertyName) in new (ProductFileDto, Func<Product, Jetveo.Runtime.Api.Documents.IDocument>, string, string)[]
                 {
                     (dto.Logo, p => p.Logo, "logo", "Logo"),
                     (dto.RefLogo, p => p.RefLogo, "references logo", "RefLogo"),
                 })
        {
            var bytes = ProductFileDto.Decode(file, out var decodeError);
            if (decodeError != null)
                LogWarning($"Product '{product.Name}': {label} not imported - {decodeError}");
            else if (bytes != null)
                ImportDocumentRevision(db, ref product, isNew, field, label, propertyName,
                    string.IsNullOrWhiteSpace(file.FileName) ? "logo.png" : file.FileName, bytes);
        }

        db.SaveChanges();
        return product;
    }

    private static void ImportDocumentRevision(AppDatabase db, ref Product product, bool isNew,
        Func<Product, Jetveo.Runtime.Api.Documents.IDocument> field, string label, string propertyName,
        string fileName, byte[] bytes)
    {

        if (isNew && field(product) == null)
        {
            db.SaveChanges();
            var id = product.Id;
            product = In(db, db.ProductSet).FirstOrDefault(p => p.Id == id) ?? product;
        }

        var document = field(product);
        if (document == null)
        {
            LogError($"Product '{product.Name}': the {propertyName} document is missing, {label} '{fileName}' was not imported. Upload it once manually in the designer; subsequent imports will version it on their own.", null);
            return;
        }

        var hasCurrent = document.HasAnyRevision();

        byte[] current = null;
        if (hasCurrent)
        {
            try { current = document.GetLatestRevision().Content; }
            catch (Exception ex) { LogWarning($"Product '{product.Name}': the content of the {label} revision cannot be read ({ex.Message}), a new revision will be written."); }
        }

        if (!hasCurrent || current == null || !current.AsSpan().SequenceEqual(bytes))
        {
            document.AddRevision(fileName, bytes);
            LogInfo($"Product '{product.Name}': {label} '{fileName}' written as a new revision ({bytes.Length} B).");
        }
        else
        {
            LogDebug($"Product '{product.Name}': {label} '{fileName}' has not changed, no revision added.");
        }
    }

    public static Dictionary<string, Product> ImportAll(AppDatabase db, List<ProductSettingsDto> importList, Dictionary<string, PromptSetting> promptByKey)
    {
        var byKey = new Dictionary<string, Product>();
        var pairs = new List<(ProductSettingsDto Dto, Product Product)>();
        foreach (var dto in importList)
        {
            try
            {
                var product = ImportSingleProduct(db, dto, promptByKey, out var isNew);
                var effectiveKey = !string.IsNullOrWhiteSpace(dto.Key) ? dto.Key : product.Id.ToString();
                byKey[effectiveKey] = product;
                pairs.Add((dto, product));
            }
            catch (Exception ex)
            {
                LogError($"Import of product '{dto.Name}' failed", ex);
            }
        }

        foreach (var pair in pairs)
        {
            if (string.IsNullOrWhiteSpace(pair.Dto.ParentProductKey))
                continue;

            var parent = ResolveByKey(byKey, pair.Dto.ParentProductKey, pair.Dto.Name, "ParentProduct");

            if (parent == null)
                continue;

            if (!ProductFamilyUtils.IsValidParent(pair.Product, parent))
            {
                LogError($"Product '{pair.Dto.Name}': invalid ParentProduct (it would make a cycle), the link was not set.", null);
                continue;
            }
            pair.Product.ParentProduct = parent;
        }
        db.SaveChanges();

        var tierPairs = new List<(PriceTierDto Dto, PriceTier Tier)>();
        foreach (var pair in pairs)
        {
            foreach (var tierDto in pair.Dto.PriceTiers ?? new List<PriceTierDto>())
            {
                try
                {
                    PriceTier tier = null;
                    if (Guid.TryParse(tierDto.Key, out var tierId))
                        tier = InTiers(db).FirstOrDefault(t => t.Id == tierId);
                    if (tier == null)
                        tier = db.PriceTierSet.FirstOrDefault(t => t.Product == pair.Product && t.Name == tierDto.Name);

                    tier ??= db.PriceTierSet.Add(new PriceTier());
                    tier.Product = pair.Product;
                    tier.Name = tierDto.Name ?? "";
                    tier.Order = tierDto.Order;
                    if (tierDto.Archived.HasValue)
                        tier.Archived = tierDto.Archived.Value;
                    if (tierDto.DeliveryApp != null)
                    {
                        if (ErpDelivery.IsApp(tierDto.DeliveryApp) || string.IsNullOrWhiteSpace(tierDto.DeliveryApp))
                        {
                            tier.DeliveredIn = ErpDelivery.AppEntry(tierDto.DeliveryApp);
                        }
                        else
                            LogWarning($"Price tier '{tierDto.Name}': unknown DeliveryApp '{tierDto.DeliveryApp}' (NONE, MAKEJ), left unchanged.");
                    }

                    tierPairs.Add((tierDto, tier));
                }
                catch (Exception ex)
                {
                    LogError($"Import of price tier '{tierDto.Name}' of product '{pair.Dto.Name}' failed", ex);
                }
            }
        }
        db.SaveChanges();

        foreach (var pair in tierPairs)
        {
            foreach (var itemDto in pair.Dto.PriceItems ?? new List<PriceItemDto>())
            {
                try
                {
                    PriceItem item = null;
                    if (Guid.TryParse(itemDto.Key, out var itemId))
                        item = InItems(db).FirstOrDefault(i => i.Id == itemId);
                    if (item == null)
                    {
                        var tierId = pair.Tier.Id;
                        item = db.PriceItemSet.FirstOrDefault(i => i.PriceTier != null
                            && i.PriceTier.Id == tierId
                            && i.Name == itemDto.Name);
                    }

                    item ??= db.PriceItemSet.Add(new PriceItem());
                    item.PriceTier = pair.Tier;
                    item.Name = itemDto.Name ?? "";
                    item.Price = itemDto.Price;
                    item.Recurring = itemDto.Recurring;

                    if (!string.IsNullOrWhiteSpace(itemDto.PriceItemType))
                    {
                        var type = PriceItemType.AllEntries.FirstOrDefault(x => x.Code == itemDto.PriceItemType);
                        if (type != null)
                            item.PriceItemType = type;
                        else
                            LogWarning($"Price list item '{itemDto.Name}': unknown PriceItemType "
                                + $"'{itemDto.PriceItemType}', left unchanged.");
                    }

                    if (itemDto.From.HasValue)
                        item.From = itemDto.From.Value;
                    if (itemDto.To.HasValue)
                        item.To = itemDto.To.Value;
                    if (itemDto.Count.HasValue)
                        item.Count = itemDto.Count.Value;
                    if (itemDto.Order.HasValue)
                        item.Order = itemDto.Order.Value;
                    if (itemDto.Optional.HasValue)
                        item.Optional = itemDto.Optional.Value;
                    if (itemDto.OrderGroup.HasValue)
                        item.OrderGroup = itemDto.OrderGroup.Value;
                    if (itemDto.BillingMonths.HasValue)
                        item.BillingMonths = itemDto.BillingMonths.Value;
                    if (itemDto.ErpAsOffer.HasValue)
                        item.ErpAsOffer = itemDto.ErpAsOffer.Value;
                    if (itemDto.InvoiceOnCompletion.HasValue)
                        item.InvoiceOnCompletion = itemDto.InvoiceOnCompletion.Value;
                    if (itemDto.Unit != null)
                        item.Unit = itemDto.Unit.Trim();
                    if (itemDto.Delivery != null)
                    {
                        if (ErpDelivery.IsKind(itemDto.Delivery) || string.IsNullOrWhiteSpace(itemDto.Delivery))
                        {
                            item.DeliveryKind = ErpDelivery.KindEntry(itemDto.Delivery);
                        }
                        else
                            LogWarning($"Price list item '{itemDto.Name}': unknown Delivery '{itemDto.Delivery}' (NONE, PROJECT, SUPPORT, RATE), left unchanged.");
                    }
                    if (itemDto.Description != null)
                        item.Description = itemDto.Description;
                }
                catch (Exception ex)
                {
                    LogError($"Import of price list item '{itemDto.Name}' in price tier '{pair.Dto.Name}' failed", ex);
                }
            }
        }
        db.SaveChanges();
        return byKey;
    }

    internal static string GatewayModelName(AiModelDto dto)
    {
        var name = (dto.Model ?? "").Trim();
        if (name.Length == 0 || name.Contains('/'))
            return name;

        var prefix = (dto.AIProvider ?? "").Trim().ToUpperInvariant() switch
        {
            "GEMINI" => "gemini/",
            "CLAUDE" => "anthropic/",
            "OPENAI" => "openai/",
            _ => null,
        };
        if (prefix != null)
            return prefix + name;

        LogWarning($"AI model '{dto.Name}': model '{name}' has no provider prefix (e.g. gemini/{name}); "
            + "calls on it will fail until it is fixed.");
        return name;
    }

    private static readonly System.Threading.AsyncLocal<bool?> sharedCatalog = new System.Threading.AsyncLocal<bool?>();

    public static IDisposable SharedCatalog(bool writable)
    {
        var previous = sharedCatalog.Value;
        sharedCatalog.Value = writable;
        return new CatalogScope(previous);
    }

    private static bool SharedCatalogWritable => sharedCatalog.Value ?? false;

    private sealed class CatalogScope : IDisposable
    {
        private readonly bool? previous;
        public CatalogScope(bool? previous) { this.previous = previous; }
        public void Dispose() => sharedCatalog.Value = previous;
    }

    private static IQueryable<T> In<T>(AppDatabase db, IQueryable<T> set) where T : class, ITenantOwned
        => Scope.OfTenant(db, TenantRun.Ambient(db), set);

    private static IQueryable<PriceTier> InTiers(AppDatabase db)
    {
        var t = TenantRun.Ambient(db);
        return t == null ? db.PriceTierSet.Where(x => false) : db.PriceTierSet.Where(x => x.Product.Tenant == t);
    }

    private static IQueryable<PriceItem> InItems(AppDatabase db)
    {
        var t = TenantRun.Ambient(db);
        return t == null ? db.PriceItemSet.Where(x => false) : db.PriceItemSet.Where(x => x.PriceTier.Product.Tenant == t);
    }

    public static Dictionary<string, AIModel> ImportAiModels(AppDatabase db, List<AiModelDto> importList)
    {
        var byKey = new Dictionary<string, AIModel>();
        foreach (var dto in importList ?? new List<AiModelDto>())
        {
            try
            {
                AIModel existing = null;
                if (dto.Id.HasValue)
                    existing = db.AIModelSet.FirstOrDefault(m => m.Id == dto.Id.Value);
                if (existing == null && Guid.TryParse(dto.Key, out var id))
                    existing = db.AIModelSet.FirstOrDefault(m => m.Id == id);
                if (existing == null)
                    existing = db.AIModelSet.FirstOrDefault(m => m.Name == dto.Name);

                if (!SharedCatalogWritable)
                {
                    if (existing == null)
                        LogWarning($"AI model '{dto.Name}' is not in the shared catalogue - ask the operator to add it; the prompts that name it keep their model.");
                    else
                        byKey[!string.IsNullOrWhiteSpace(dto.Key) ? dto.Key : existing.Id.ToString()] = existing;
                    continue;
                }

                var model = existing ?? db.AIModelSet.Add(new AIModel());
                model.Name = dto.Name ?? "";
                model.Model = GatewayModelName(dto);
                model.MaxTokens = dto.MaxTokens;
                model.Temperature = dto.Temperature;
                model.Thinking = dto.Thinking ?? "";

                db.SaveChanges();

                var effectiveKey = !string.IsNullOrWhiteSpace(dto.Key) ? dto.Key : model.Id.ToString();
                byKey[effectiveKey] = model;
            }
            catch (Exception ex)
            {
                LogError($"Import of AI Model '{dto.Name}' failed", ex);
            }
        }

        foreach (var dto in importList ?? new List<AiModelDto>())
        {
            if (dto.BackupModelKey == null || !byKey.TryGetValue(GetKeyOrId(dto), out var model))
                continue;
            try
            {
                AIModel backup = null;
                if (dto.BackupModelKey.Length > 0 && !byKey.TryGetValue(dto.BackupModelKey, out backup))
                {
                    LogWarning($"AI model '{dto.Name}': backupModelKey '{dto.BackupModelKey}' is not in this file — backup link left unchanged.");
                    continue;
                }
                if (backup != null && backup.Id == model.Id)
                {
                    LogWarning($"AI model '{dto.Name}': backupModelKey points at itself — ignored.");
                    continue;
                }
                model.BackupModel = backup;
                db.SaveChanges();
            }
            catch (Exception ex)
            {
                LogError($"Import of the backup model for AI Model '{dto.Name}' failed", ex);
            }
        }
        return byKey;
    }

    private static string GetKeyOrId(AiModelDto dto) =>
        !string.IsNullOrWhiteSpace(dto.Key) ? dto.Key : dto.Id?.ToString() ?? "";

    public static Dictionary<string, PromptSetting> ImportPromptSettings(
        AppDatabase db,
        List<PromptSettingDto> importList,
        Dictionary<string, Product> productByKey,
        bool linkProducts = true,
        Dictionary<string, AIModel> aiModelByKey = null)
    {
        var byKey = new Dictionary<string, PromptSetting>();
        EditBlockPromptKeys.Clear();
        foreach (var dto in importList)
        {
            try
            {

                PromptSetting existing = null;
                if (dto.Id.HasValue)
                    existing = In(db, db.PromptSettingSet).FirstOrDefault(p => p.Id == dto.Id.Value);
                if (existing == null && Guid.TryParse(dto.Key, out var id))
                    existing = In(db, db.PromptSettingSet).FirstOrDefault(p => p.Id == id);
                if (existing == null)
                    existing = In(db, db.PromptSettingSet).FirstOrDefault(p => p.Name == dto.Name);

                var isNew = existing == null;

                var prompt = existing ?? db.PromptSettingSet.Add(new PromptSetting { Tenant = TenantRun.Ambient(db) });
                prompt.Name = dto.Name ?? "";
                prompt.Prompt = dto.Prompt ?? "";

                if (dto.FullContent == false && !string.IsNullOrWhiteSpace(dto.Key))
                    EditBlockPromptKeys.Add(dto.Key);

                if (aiModelByKey != null)
                    SetIfResolved(aiModelByKey, dto.AiModelKey, dto.Name, "AIModel", m => prompt.AIModel = m);
                if (AiService.SafeAiModel(prompt) == null)
                    LogWarning($"Prompt '{dto.Name}': no AI Model (aiModelKey missing or unknown) — it will run on the GEMINI default until one is set.");

                if (dto.Archived.HasValue) prompt.Archived = dto.Archived.Value;

                if (!string.IsNullOrWhiteSpace(dto.DefaultPromptFor))
                {
                    var role = DefaultPromptFor.AllEntries.FirstOrDefault(x => x.Code == dto.DefaultPromptFor);
                    if (role != null)
                        prompt.DefaultPromptFor = role;
                    else
                        LogWarning($"Prompt '{dto.Name}': unknown DefaultPromptFor '{dto.DefaultPromptFor}', left unchanged.");
                }

                if (linkProducts)
                {
                    if (string.IsNullOrWhiteSpace(dto.ProductKey))
                        prompt.Product = null;
                    else
                        SetIfResolved(productByKey, dto.ProductKey, dto.Name, "Product",
                            p => prompt.Product = p);
                }

                db.SaveChanges();

                var effectiveKey = !string.IsNullOrWhiteSpace(dto.Key) ? dto.Key : prompt.Id.ToString();
                byKey[effectiveKey] = prompt;
            }
            catch (Exception ex)
            {
                LogError($"Import of Prompt Setting '{dto.Name}' failed", ex);
            }
        }
        return byKey;
    }

    public static SettingsExportDto Deserialize(string yaml) =>
        new YamlDotNet.Serialization.DeserializerBuilder()
            .WithNamingConvention(YamlDotNet.Serialization.NamingConventions.CamelCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build()
            .Deserialize<SettingsExportDto>(yaml);

    public static Dictionary<string, DocumentTemplate> ImportDocumentTemplates(
        AppDatabase db,
        List<DocumentTemplateDto> importList,
        Dictionary<string, PromptSetting> promptByKey,
        Dictionary<string, Product> productByKey)
    {
        var byKey = new Dictionary<string, DocumentTemplate>();
        if (importList == null)
            return byKey;

        foreach (var dto in importList)
        {
            try
            {

                DocumentTemplate existing = null;
                if (dto.Id.HasValue)
                    existing = In(db, db.DocumentTemplateSet).FirstOrDefault(t => t.Id == dto.Id.Value);
                if (existing == null && Guid.TryParse(dto.Key, out var id))
                    existing = In(db, db.DocumentTemplateSet).FirstOrDefault(t => t.Id == id);
                if (existing == null)
                    existing = In(db, db.DocumentTemplateSet).FirstOrDefault(t => t.Name == dto.Name);

                var template = existing ?? db.DocumentTemplateSet.Add(new DocumentTemplate { Tenant = TenantRun.Ambient(db) });
                template.Name = dto.Name ?? "";
                template.Body = dto.Body ?? "";
                template.NumberPrefix = dto.NumberPrefix ?? "";

                if (!string.IsNullOrWhiteSpace(dto.DocumentType))
                {
                    var type = ResolveDocumentType(db, dto.DocumentType);
                    if (type != null) template.DocumentType = type;
                }

                if (dto.Signable.HasValue) template.Signable = dto.Signable.Value;

                if (dto.ProductSection.HasValue) template.ProductSection = dto.ProductSection.Value;
                else if (dto.DocumentRules != null) template.ProductSection = false;
                if (dto.Order.HasValue) template.Order = dto.Order.Value;
                if (dto.Archived.HasValue) template.Archived = dto.Archived.Value;

                SetIfResolved(productByKey, dto.ProductKey, dto.Name, "DocumentTemplate.Product",
                    p => template.Product = p);

                if (dto.DocumentRules != null)
                {
                    template.FillPrompt = null;
                    template.BriefPrompt = null;
                    SetIfResolved(promptByKey, dto.FillPromptKey, dto.Name, "DocumentTemplate.FillPrompt", x => template.FillPrompt = x);
                    SetIfResolved(promptByKey, dto.BriefPromptKey, dto.Name, "DocumentTemplate.BriefPrompt", x => template.BriefPrompt = x);
                    template.FillInput = StepInputSource.AllEntries.FirstOrDefault(x => x.Code == dto.FillInput) ?? StepInputSource.NONE;
                    template.DefaultOwner = string.IsNullOrWhiteSpace(dto.DefaultOwnerName)
                        ? null
                        : TenantMatch.Users(db).FirstOrDefault(u => u.Name == dto.DefaultOwnerName) ?? template.DefaultOwner;
                }

                db.SaveChanges();

                var effectiveKey = !string.IsNullOrWhiteSpace(dto.Key) ? dto.Key : template.Id.ToString();
                byKey[effectiveKey] = template;
            }
            catch (Exception ex)
            {
                LogError($"Import of document template '{dto.Name}' failed", ex);
            }
        }

        return byKey;
    }

    public static void ImportDocumentRules(AppDatabase db, List<DocumentTemplateDto> importList,
        Dictionary<string, DocumentTemplate> templateByKey, Dictionary<string, DefaultActivity> activityByKey)
    {
        foreach (var dto in importList ?? new List<DocumentTemplateDto>())
        {
            if (dto.DocumentRules == null || dto.Key == null || !templateByKey.TryGetValue(dto.Key, out var template))
                continue;
            try
            {
                DocumentConfig.ClearRules(db, template);
                foreach (var ruleDto in dto.DocumentRules)
                {
                    var status = DocumentStatus.AllEntries.FirstOrDefault(x => x.Code == ruleDto.DocumentStatus);
                    if (status == null)
                    {
                        LogWarning($"'{dto.Name}': unknown DocumentStatus '{ruleDto.DocumentStatus}' in documentRules, skipped.");
                        continue;
                    }
                    var rule = db.DocumentRuleSet.Add(new DocumentRule
                    {
                        DocumentTemplate = template, DocumentStatus = status,
                        MoveToNextStage = DealStage.AllEntries.FirstOrDefault(x => x.Code == ruleDto.MoveToNextStage) ?? DealStage._0NONE,
                    });
                    db.SaveChanges();
                    foreach (var key in ruleDto.NextActivitiesKeys ?? new List<string>())
                    {
                        var target = ResolveActivityRef(db, activityByKey, key, dto.Name, $"documentRules[{status.Code}].nextActivities");
                        if (target != null) rule.NextActivities.Add(target);
                    }
                    foreach (var key in ruleDto.NextTemplatesKeys ?? new List<string>())
                    {
                        var next = ResolveTemplateRef(db, templateByKey, key, dto.Name, $"documentRules[{status.Code}].nextTemplates");
                        if (next != null && !rule.NextTemplates.Any(x => x.Id == next.Id)) rule.NextTemplates.Add(next);
                    }
                    db.SaveChanges();
                }
            }
            catch (Exception ex)
            {
                LogError($"Import of the rules of document template '{dto.Name}' failed", ex);
            }
        }
    }

    public static Dictionary<string, DefaultActivity> ImportDefaultActivities(
        AppDatabase db,
        List<DefaultActivitySettingsDto> importList,
        Dictionary<string, PromptSetting> promptByKey,
        Dictionary<string, Product> productByKey,
        Dictionary<string, DocumentTemplate> documentTemplateByKey = null,
        int formatVersion = SettingsFormat.Current)
    {
        documentTemplateByKey ??= new Dictionary<string, DocumentTemplate>();
        var stepsAreDocuments = formatVersion < SettingsFormat.RuleDocuments;
        var byKey = new Dictionary<string, DefaultActivity>();
        var pairs = new List<(DefaultActivitySettingsDto Dto, DefaultActivity Activity)>();

        foreach (var dto in importList)
        {
            try
            {

                DefaultActivity existing = null;
                if (dto.Id.HasValue)
                    existing = In(db, db.DefaultActivitySet).FirstOrDefault(a => a.Id == dto.Id.Value);
                if (existing == null && Guid.TryParse(dto.Key, out var id))
                    existing = In(db, db.DefaultActivitySet).FirstOrDefault(a => a.Id == id);
                if (existing == null)
                    existing = In(db, db.DefaultActivitySet).FirstOrDefault(a => a.Name == dto.Name);

                var isNew = existing == null;

                ActivityType activityType = ActivityType.Meeting;
                if (!string.IsNullOrWhiteSpace(dto.Type))
                {
                    var parsed = ActivityType.AllEntries.FirstOrDefault(x => x.Code == dto.Type);
                    if (parsed != null)
                        activityType = parsed;
                    else
                        LogWarning($"Activity '{dto.Name}': unknown Type '{dto.Type}', Meeting fallback used.");
                }

                var activity = existing ?? db.DefaultActivitySet.Add(new DefaultActivity { Tenant = TenantRun.Ambient(db), Key = "" });
                activity.Name = dto.Name ?? "";
                activity.Type = activityType;
                activity.Description = dto.Description ?? "";
                activity.ApiUrl = dto.ApiUrl ?? "";
                activity.ApiPayload = dto.ApiPayload ?? "";
                activity.EmailSubject = dto.EmailSubject ?? "";

                if (dto.Archived.HasValue) activity.Archived = dto.Archived.Value;

                if (dto.DaysOffset.HasValue)
                    activity.DaysOffset = dto.DaysOffset.Value;

                if (dto.ExpectedDuration.HasValue)
                    activity.ExpectedDuration = Math.Max(0, dto.ExpectedDuration.Value);

                if (dto.Favorite.HasValue)
                    activity.Favorite = dto.Favorite.Value;

                if (dto.StepKey != null)
                    activity.Key = StepKeys.Normalize(dto.StepKey);

                if (!string.IsNullOrWhiteSpace(dto.DefaultActivityState))
                {
                    var defaultState = ActivityState.AllEntries.FirstOrDefault(x => x.Code == dto.DefaultActivityState);

                    if (defaultState == ActivityState.AI)
                    {
                        LogWarning($"Activity '{dto.Name}': DefaultActivityState AI is set by the application only - NEW is used.");
                        defaultState = ActivityState.NEW;
                    }
                    if (defaultState != null)
                        activity.DefaultActivityState = defaultState;
                    else
                        LogWarning($"Activity '{dto.Name}': unknown DefaultActivityState '{dto.DefaultActivityState}', left unchanged.");
                }

                var stepOpCode = MapLegacyStepOperation(dto, out var legacyNote);
                if (legacyNote != null)
                    LogInfo($"Activity '{dto.Name}': {legacyNote}");

                if (!string.IsNullOrWhiteSpace(stepOpCode))
                {
                    var stepOp = StepOperation.AllEntries.FirstOrDefault(x => x.Code == stepOpCode);
                    if (stepOp != null) activity.StepOperation = stepOp;
                    else LogWarning($"Activity '{dto.Name}': unknown StepOperation '{stepOpCode}', left unchanged.");
                }

                if (stepsAreDocuments && !dto.Archived.HasValue && activity.Archived
                    && activity.StepOperation == StepOperation.DOCUMENT_FILL)
                {
                    activity.Archived = false;
                    LogInfo($"Activity '{dto.Name}': a document step of a file from before format {SettingsFormat.RuleDocuments}, "
                        + "it is read as a live step again and converted after the import.");
                }

                if (!string.IsNullOrWhiteSpace(dto.StepVisibility))
                {
                    var vis = StepVisibility.AllEntries.FirstOrDefault(x => x.Code == dto.StepVisibility);
                    if (vis != null) activity.StepVisibility = vis;
                    else LogWarning($"Activity '{dto.Name}': unknown StepVisibility '{dto.StepVisibility}', left unchanged.");
                }

                if (!string.IsNullOrWhiteSpace(dto.StepInputSource))
                {
                    if (dto.StepInputSource == "ENTITY_FIELD" || dto.StepInputSource == "SIGNED_DOCUMENT")
                        LogWarning($"Activity '{dto.Name}': step input '{dto.StepInputSource}' is retired, left unchanged.");
                    else
                    {
                        var src = StepInputSource.AllEntries.FirstOrDefault(x => x.Code == dto.StepInputSource);
                        if (src != null) activity.StepInputSource = src;
                        else LogWarning($"Activity '{dto.Name}': unknown StepInputSource '{dto.StepInputSource}', left unchanged.");
                    }
                }

                if (!string.IsNullOrWhiteSpace(dto.ToolName) && dto.ToolName != "NONE" && dto.ToolName != "TRANSCRIBE")
                    LogWarning($"Activity '{dto.Name}': toolName '{dto.ToolName}' is ignored — tools were removed together with the TRANSFORM operation.");

                if (!string.IsNullOrWhiteSpace(dto.DeliveryChannel) && dto.DeliveryChannel != "NONE")
                    LogWarning($"Activity '{dto.Name}': deliveryChannel '{dto.DeliveryChannel}' is ignored — the DELIVER operation was removed; "
                        + "e-mails are sent by the SEND state and the calendar follows its own configuration.");

                SetIfResolved(documentTemplateByKey, dto.DocumentTemplateKey, dto.Name, "DocumentTemplate",
                    tpl => activity.DocumentTemplate = tpl);

                if (dto.AutoComplete.HasValue)
                    activity.AutoComplete = dto.AutoComplete.Value;

                if (dto.PersonalizeByEdits.HasValue)
                    activity.PersonalizeByEdits = dto.PersonalizeByEdits.Value;

                if (dto.ImplicitStep.HasValue)
                    activity.ImplicitStep = dto.ImplicitStep.Value;

                if (dto.ImplicitAfterTypes != null)
                {
                    var afterTypes = activity.ImplicitAfterType;
                    if (afterTypes == null)
                    {
                        LogWarning($"Activity '{dto.Name}': the ImplicitAfterType collection is null, the types will not be set.");
                    }
                    else
                    {
                        afterTypes.Clear();
                        foreach (var code in dto.ImplicitAfterTypes)
                        {
                            var t = ActivityType.AllEntries.FirstOrDefault(x => x.Code == code);
                            if (t != null) afterTypes.Add(t);
                            else LogWarning($"Activity '{dto.Name}': unknown ImplicitAfterType '{code}', skipped.");
                        }
                    }
                }

                db.SaveChanges();

                var effectiveKey = !string.IsNullOrWhiteSpace(dto.Key) ? dto.Key : activity.Id.ToString();
                byKey[effectiveKey] = activity;

                pairs.Add((dto, activity));
            }
            catch (Exception ex)
            {
                LogError($"Import of Default Activity '{dto.Name}' failed (phase A)", ex);
            }
        }

        var archivedByFile = pairs.Where(p => p.Dto.Archived == true).Select(p => p.Activity.Id).ToHashSet();

        foreach (var (dto, activity) in pairs)
        {
            try
            {

                var inputKey = dto.InputPromptKey ?? dto.NewActivityPromptKey;
                if (inputKey != null && inputKey.Trim().Length == 0)
                    activity.InputPrompt = null;
                else
                    SetIfResolved(promptByKey, inputKey, dto.Name, "InputPrompt", p => activity.InputPrompt = p);
                activity.Product = ResolveByKey(productByKey, dto.ProductKey, dto.Name, "Product");

                if (!string.IsNullOrWhiteSpace(dto.DocumentType)
                    && activity.StepOperation == StepOperation.DOCUMENT_FILL
                    && activity?.DocumentTemplate == null)
                {
                    var pinned = FindTemplateByTypeName(db, dto.DocumentType, activity.Product);
                    if (pinned != null)
                    {
                        activity.DocumentTemplate = pinned;
                        LogInfo($"Activity '{dto.Name}': legacy documentType '{dto.DocumentType}' resolved to the pinned template '{pinned.Name}'.");
                    }
                    else
                    {
                        LogWarning($"Activity '{dto.Name}': legacy documentType '{dto.DocumentType}' has no non-archived template "
                            + "in the catalog — pin a Document template on the step.");
                    }
                }

                var inputPromptKey = dto.InputPromptKey ?? dto.NewActivityPromptKey ?? "";
                if (!dto.PersonalizeByEdits.HasValue && !activity.PersonalizeByEdits
                    && EditBlockPromptKeys.Contains(inputPromptKey))
                {
                    activity.PersonalizeByEdits = true;
                    LogInfo($"Activity '{dto.Name}': the Input Prompt used the edit-block mode (fullContent: false) — PersonalizeByEdits switched on.");
                }

                SetIfResolved(promptByKey, dto.OutputPromptKey ?? dto.StepPromptKey, dto.Name, "OutputPrompt",
                    p => activity.OutputPrompt = p);

                if (activity.OutputPrompt == null)
                {
                    var op = activity.StepOperation?.Code;
                    var legacyKey =
                        op == "AUDIO_TRANSCRIPT" ? dto.ActivityTranscriptPromptKey
                        : op == "AI_CALL_SUMMARY" ? dto.ActivitySummaryPromptKey
                        : null;

                    if (!string.IsNullOrWhiteSpace(legacyKey))
                    {
                        SetIfResolved(promptByKey, legacyKey, dto.Name, "OutputPrompt (legacy)",
                            p => activity.OutputPrompt = p);
                        if (activity.OutputPrompt != null)
                            LogInfo($"Activity '{dto.Name}': legacy {op} prompt taken over as OutputPrompt.");
                    }
                }

                if (dto.DefaultAssignmentToName != null && dto.DefaultAssignmentToName.Trim().Length == 0)
                    activity.DefaultAssignmentTo = null;
                else if (!string.IsNullOrWhiteSpace(dto.DefaultAssignmentToName))
                {
                    var user = TenantMatch.Users(db).FirstOrDefault(u => u.Name == dto.DefaultAssignmentToName);
                    if (user != null)
                        activity.DefaultAssignmentTo = user;
                }

                db.SaveChanges();

                ImportResultConfig(db, activity, dto.ActivityResultConfig, byKey, documentTemplateByKey, formatVersion, archivedByFile);

                db.SaveChanges();
            }
            catch (Exception ex)
            {
                LogError($"Import of Default Activity '{dto.Name}' failed", ex);
            }
        }

        RemoveOrphanRules(db);

        return byKey;
    }

    private static void RemoveOrphanRules(AppDatabase db)
    {
        List<ActivityRules> orphans;
        try
        {
            var ownerIds = db.DefaultActivitySet.Select(a => a.Id).ToHashSet();
            orphans = db.ActivityRulesSet.ToList()
                .Where(r => { var o = SafeOwner(r); return o == null || !ownerIds.Contains(o.Id); })
                .ToList();
        }
        catch (Exception ex)
        {
            LogError("Orphan rule scan failed", ex);
            return;
        }

        static DefaultActivity SafeOwner(ActivityRules r)
        {
            try { return r.DefaultActivity; }
            catch (NullReferenceException) { return null; }
        }

        foreach (var rule in orphans)
        {
            try
            {
                var targets = string.Join(", ",
                    (rule.NextActivities ?? Enumerable.Empty<DefaultActivity>()).Select(a => a.Name));
                rule.NextActivities?.Clear();
                rule.NextTemplates?.Clear();
                db.ActivityRulesSet.Delete(rule);
                db.SaveChanges();
                LogWarning($"Orphan rule {rule.Id} ({rule.ActivityState?.Code}) without an owner removed; it pointed to [{targets}].");
            }
            catch (Exception ex)
            {
                LogError($"Orphan rule {rule.Id} could not be removed", ex);
            }
        }
    }

    internal enum RuleDocuments
    {

        Replace,

        FromDocumentSteps,

        Keep,
    }

    internal static RuleDocuments RuleDocumentsOf(ActivityResultConfigDto rule, int formatVersion) =>
        rule?.NextTemplatesKeys != null ? RuleDocuments.Replace
        : formatVersion < SettingsFormat.RuleDocuments ? RuleDocuments.FromDocumentSteps
        : RuleDocuments.Keep;

    private static DocumentTemplate SafeTemplate(DefaultActivity a)
    {
        try { return a?.DocumentTemplate; }
        catch (NullReferenceException) { return null; }
    }

    private static void ImportResultConfig(
        AppDatabase db,
        DefaultActivity activity,
        List<ActivityResultConfigDto> dtoList,
        Dictionary<string, DefaultActivity> byKey,
        Dictionary<string, DocumentTemplate> templateByKey,
        int formatVersion,
        HashSet<Guid> archivedByFile)
    {

        if (dtoList == null)
            return;

        var existingConfigs = db.ActivityRulesSet
             .Where(c => c.DefaultActivity != null && c.DefaultActivity.Id == activity.Id)
             .ToList();

        var incomingStateCodes = dtoList
            .Select(d => d.ActivityState)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToHashSet();

        var toRemove = existingConfigs
            .Where(c => c.ActivityState == null || !incomingStateCodes.Contains(c.ActivityState.Code))
            .ToList();
        foreach (var c in toRemove)
        {
            db.ActivityRulesSet.Delete(c);
            existingConfigs.Remove(c);
        }

        foreach (var configDto in dtoList)
        {
            if (string.IsNullOrWhiteSpace(configDto.ActivityState))
            {
                LogWarning($"'{activity.Name}': ActivityResultConfig without an ActivityState skipped.");
                continue;
            }

            var state = ActivityState.AllEntries.FirstOrDefault(x => x.Code == configDto.ActivityState);
            if (state == null)
            {
                LogWarning($"'{activity.Name}': unknown ActivityState '{configDto.ActivityState}' in ActivityResultConfig, skipped.");
                continue;
            }

            var config = existingConfigs.FirstOrDefault(c => c.ActivityState == state);
            if (config == null)
            {
                var newConfig = new ActivityRules
                {
                    DefaultActivity = activity,
                    ActivityState = state
                };
                db.ActivityRulesSet.Add(newConfig);
                db.SaveChanges();

                config = db.ActivityRulesSet.FirstOrDefault(c => c.Id == newConfig.Id);
                if (config == null)
                {
                    LogError($"'{activity.Name}': the newly created ActivityResultConfig[{state.Code}] could not be reloaded after saving.", null);
                    continue;
                }
                existingConfigs.Add(config);
            }

            if (!string.IsNullOrWhiteSpace(configDto.MoveToNextStage))
            {
                var stage = DealStage.AllEntries.FirstOrDefault(x => x.Code == configDto.MoveToNextStage);
                if (stage != null)
                    config.MoveToNextStage = stage;
                else
                    LogWarning($"'{activity.Name}': unknown MoveToNextStage '{configDto.MoveToNextStage}' in ActivityResultConfig[{state.Code}].");
            }
            else
            {

                config.MoveToNextStage = DealStage._0NONE;
            }

            var owner = ResolveActivityRef(db, byKey, configDto.DefaultActivityKey, activity.Name,
                $"ActivityResultConfig[{state.Code}].DefaultActivity");
            config.DefaultActivity = owner ?? activity;

            var documents = RuleDocumentsOf(configDto, formatVersion);
            var nextTemplates = config.NextTemplates;
            if (nextTemplates == null)
            {
                LogWarning($"'{activity.Name}': the NextTemplates collection was null on config {state.Code}, its documents were not set.");
            }
            else if (documents == RuleDocuments.Replace)
            {
                nextTemplates.Clear();
                foreach (var key in configDto.NextTemplatesKeys)
                {
                    var template = ResolveTemplateRef(db, templateByKey, key, activity.Name, $"ActivityResultConfig[{state.Code}].NextTemplates");
                    if (template != null && !nextTemplates.Any(t => t.Id == template.Id))
                        nextTemplates.Add(template);
                }
            }
            else if (documents == RuleDocuments.FromDocumentSteps && nextTemplates.Count > 0)
            {
                LogInfo($"'{activity.Name}': rule {state.Code} comes from a file of format 1, its {nextTemplates.Count} next document(s) "
                    + "are replaced by the documents of the document steps the file lists.");
                nextTemplates.Clear();
            }

            if (config.NextActivities == null)
            {
                LogWarning($"'{activity.Name}': the NextActivities collection was null on config {state.Code}, skipping.");
            }
            else
            {
                config.NextActivities.Clear();
                foreach (var key in configDto.DefaultActivitiesKeys ?? new List<string>())
                {
                    var target = ResolveActivityRef(db, byKey, key, activity.Name, $"ActivityResultConfig[{state.Code}].DefaultActivities");
                    if (target == null)
                        continue;

                    if (documents == RuleDocuments.FromDocumentSteps && nextTemplates != null
                        && target.Archived && !archivedByFile.Contains(target.Id)
                        && target.StepOperation == StepOperation.DOCUMENT_FILL && SafeTemplate(target) is DocumentTemplate stepTemplate)
                    {
                        if (stepTemplate.Archived)
                            LogWarning($"'{activity.Name}': rule {state.Code} lists the document step '{target.Name}', whose template "
                                + $"'{stepTemplate.Name}' is archived - no document is created.");
                        else if (!nextTemplates.Any(t => t.Id == stepTemplate.Id))
                            nextTemplates.Add(stepTemplate);
                        continue;
                    }

                    config.NextActivities.Add(target);
                }
            }
        }

        db.SaveChanges();
    }

    public static Dictionary<string, InquirySource> ImportInquirySources(
        AppDatabase db,
        List<InquirySourceDto> importList,
        Dictionary<string, DefaultActivity> activityByKey,
        Dictionary<string, Product> productByKey)
    {
        var byKey = new Dictionary<string, InquirySource>();

        foreach (var dto in importList)
        {
            try
            {

                if (dto.DefaultActivitiesKeys == null && !string.IsNullOrWhiteSpace(dto.DefaultActivityKey))
                    dto.DefaultActivitiesKeys = new List<string> { dto.DefaultActivityKey };

                InquirySource existing = null;
                if (dto.Id.HasValue)
                    existing = In(db, db.InquirySourceSet).FirstOrDefault(l => l.Id == dto.Id.Value);
                if (existing == null && Guid.TryParse(dto.Key, out var id))
                    existing = In(db, db.InquirySourceSet).FirstOrDefault(l => l.Id == id);

                if (existing == null)
                    existing = In(db, db.InquirySourceSet)
                        .AsEnumerable()
                        .Where(l => l.Name == dto.Name)
                        .OrderBy(l => l.Archived)
                        .FirstOrDefault();

                var inquirySource = existing ?? db.InquirySourceSet.Add(new InquirySource { Tenant = TenantRun.Ambient(db) });
                inquirySource.Name = dto.Name ?? "";

                inquirySource.Product = ResolveByKey(productByKey, dto.ProductKey, dto.Name, "Product");

                if (dto.Notify.HasValue)
                    inquirySource.NotifyOwner = dto.Notify.Value;

                if (dto.Archived.HasValue) inquirySource.Archived = dto.Archived.Value;

                if (!string.IsNullOrWhiteSpace(dto.DefaultUserName))
                {
                    var user = TenantMatch.Users(db).FirstOrDefault(u => u.Name == dto.DefaultUserName);
                    if (user != null)
                        inquirySource.DefaultUser = user;
                    else
                        LogWarning($"Inquiry source '{dto.Name}': user '{dto.DefaultUserName}' does not exist on this instance, DefaultUser left unchanged.");
                }

                db.SaveChanges();

                if (dto.DefaultActivitiesKeys != null)
                {
                    var list = inquirySource.DefaultActivities;
                    if (list == null)
                        LogWarning($"Inquiry source '{dto.Name}': DefaultActivities collection is null, the list was not set.");
                    else
                    {
                        list.Clear();
                        foreach (var key in dto.DefaultActivitiesKeys)
                        {
                            var target = ResolveActivityRef(db, activityByKey, key, dto.Name, "DefaultActivities");
                            if (target != null && !list.Any(x => x.Id == target.Id))
                                list.Add(target);
                        }
                        db.SaveChanges();
                    }
                }

                var effectiveKey = !string.IsNullOrWhiteSpace(dto.Key) ? dto.Key : inquirySource.Id.ToString();
                byKey[effectiveKey] = inquirySource;
            }
            catch (Exception ex)
            {
                LogError($"Import of Inquiry source '{dto.Name}' failed", ex);
            }
        }

        return byKey;
    }

    public static Dictionary<string, DealSetting> ImportDealSettings(
        AppDatabase db,
        List<DealSettingDto> importList,
        Dictionary<string, DefaultActivity> activityByKey,
        Dictionary<string, Product> productByKey)
    {
        var byKey = new Dictionary<string, DealSetting>();
        foreach (var dto in importList)
        {
            try
            {
                var activity = ResolveActivityRef(db, activityByKey, dto.DefaultActivityKey, dto.Name, "DefaultActivity");
                var product = ResolveByKey(productByKey, dto.ProductKey, dto.Name, "Product");
                var stage = DealStage.AllEntries.FirstOrDefault(s => s.Code == dto.DealStage);
                if (activity == null || stage == null)
                {
                    LogError($"Deal Setting '{dto.Name}': a valid activity or stage '{dto.DealStage}' is missing, record skipped.", null);
                    continue;
                }

                DealSetting existing = null;
                if (dto.Id.HasValue)
                    existing = In(db, db.DealSettingSet).FirstOrDefault(d => d.Id == dto.Id.Value);
                if (existing == null && Guid.TryParse(dto.Key, out var id))
                    existing = In(db, db.DealSettingSet).FirstOrDefault(d => d.Id == id);
                if (existing == null)
                {
                    var activityId = activity.Id;
                    var productId = product?.Id;
                    existing = In(db, db.DealSettingSet).AsEnumerable().FirstOrDefault(d => d.Name == dto.Name
                        && d.DefaultActivity?.Id == activityId
                        && d.Product?.Id == productId
                        && d.DealStage == stage);
                }

                var setting = existing ?? db.DealSettingSet.Add(new DealSetting { Tenant = TenantRun.Ambient(db) });
                setting.Name = dto.Name ?? "";
                setting.Product = product;
                setting.DealStage = stage;
                setting.DefaultActivity = activity;

                if (dto.Archived.HasValue) setting.Archived = dto.Archived.Value;
                db.SaveChanges();

                var effectiveKey = !string.IsNullOrWhiteSpace(dto.Key) ? dto.Key : setting.Id.ToString();
                byKey[effectiveKey] = setting;
            }
            catch (Exception ex)
            {
                LogError($"Import of Deal Setting '{dto.Name}' failed", ex);
            }
        }
        return byKey;
    }

    public static Dictionary<string, StageCriterion> ImportStageCriteria(
        AppDatabase db,
        List<StageCriterionDto> importList,
        Dictionary<string, Product> productByKey)
    {
        var byKey = new Dictionary<string, StageCriterion>();
        foreach (var dto in importList ?? new List<StageCriterionDto>())
        {
            try
            {
                var product = ResolveByKey(productByKey, dto.ProductKey, dto.Name, "Product");
                var stage = DealStage.AllEntries.FirstOrDefault(s => s.Code == dto.DealStage);
                if (product == null || !StageCriteria.IsOpenPipelineStage(stage) || string.IsNullOrWhiteSpace(dto.Name))
                {
                    LogError($"Stage criterion '{dto.Name}': a name, a product '{dto.ProductKey}' or an open stage '{dto.DealStage}' is missing, record skipped.", null);
                    continue;
                }

                StageCriterion existing = null;
                if (dto.Id.HasValue)
                    existing = In(db, db.StageCriterionSet).FirstOrDefault(c => c.Id == dto.Id.Value);
                if (existing == null && Guid.TryParse(dto.Key, out var id))
                    existing = In(db, db.StageCriterionSet).FirstOrDefault(c => c.Id == id);
                if (existing == null)
                {
                    var wanted = StageCriteria.NormalizeKey(dto.CriterionKey);
                    if (wanted.Length == 0) wanted = StageCriteria.NormalizeKey(dto.Name);
                    existing = In(db, db.StageCriterionSet).Where(c => c.Product == product && c.DealStage == stage).AsEnumerable()
                        .FirstOrDefault(c => StageCriteria.KeyOf(c) == wanted);
                }

                var criterion = existing ?? db.StageCriterionSet.Add(new StageCriterion { Tenant = TenantRun.Ambient(db), Key = "", Question = "" });
                criterion.Name = dto.Name.Trim();
                criterion.Product = product;
                criterion.DealStage = stage;
                if (dto.CriterionKey != null) criterion.Key = dto.CriterionKey;
                if (dto.Question != null) criterion.Question = dto.Question;
                if (dto.Required.HasValue) criterion.Required = dto.Required.Value;
                if (dto.Order.HasValue) criterion.Order = dto.Order.Value;
                if (dto.Archived.HasValue) criterion.Archived = dto.Archived.Value;
                StageCriteria.StampKey(criterion);
                db.SaveChanges();

                byKey[!string.IsNullOrWhiteSpace(dto.Key) ? dto.Key : criterion.Id.ToString()] = criterion;
            }
            catch (Exception ex)
            {
                LogError($"Import of stage criterion '{dto?.Name}' failed", ex);
            }
        }
        return byKey;
    }

    public static Dictionary<string, Tag> ImportTags(AppDatabase db, List<TagDto> importList, Dictionary<string, DefaultActivity> activityByKey)
    {
        var byName = new Dictionary<string, Tag>();
        foreach (var dto in importList ?? new List<TagDto>())
        {
            try
            {
                if (string.IsNullOrWhiteSpace(dto?.Name))
                {
                    LogError("Tag without a name skipped.", null);
                    continue;
                }
                var name = dto.Name.Trim();
                var appliesTo = string.IsNullOrWhiteSpace(dto.AppliesTo) ? null : TagAppliesTo.AllEntries.FirstOrDefault(a => a.Code == dto.AppliesTo.Trim().ToUpperInvariant());
                if (!string.IsNullOrWhiteSpace(dto.AppliesTo) && appliesTo == null)
                    LogError($"Tag '{name}': unknown appliesTo '{dto.AppliesTo}', the default kept.", null);
                var colour = string.IsNullOrWhiteSpace(dto.Colour) ? null : TagColour.AllEntries.FirstOrDefault(c => c.Code == dto.Colour.Trim().ToUpperInvariant());
                if (!string.IsNullOrWhiteSpace(dto.Colour) && colour == null)
                    LogError($"Tag '{name}': unknown colour '{dto.Colour}', the default kept.", null);

                Tag existing = null;
                if (dto.Id.HasValue)
                    existing = In(db, db.TagSet).FirstOrDefault(t => t.Id == dto.Id.Value);
                if (existing == null)
                {
                    var kind = appliesTo ?? TagAppliesTo.DEAL;
                    existing = In(db, db.TagSet).Where(t => t.Name == name).AsEnumerable().FirstOrDefault(t => t.AppliesTo == kind);
                }

                var tag = existing;
                if (tag == null)
                {
                    tag = db.TagSet.Add(new Tag
                    {
                        Name = name,
                        Tenant = TenantRun.Ambient(db),
                        AppliesTo = appliesTo ?? TagAppliesTo.DEAL,
                        Colour = colour ?? TagPalette.NextFor(db, TenantRun.Ambient(db)),
                    });
                }
                else
                {
                    tag.Name = name;
                    if (appliesTo != null) tag.AppliesTo = appliesTo;
                    if (colour != null) tag.Colour = colour;
                }

                if (dto.ActivityTemplate != null || dto.RepeatEveryDays != null)
                {
                    var template = FindTemplateByNameOrKey(db, activityByKey, dto.ActivityTemplate);
                    if (template == null || dto.RepeatEveryDays == null || dto.RepeatEveryDays < 1)
                    {
                        if (!string.IsNullOrWhiteSpace(dto.ActivityTemplate) || dto.RepeatEveryDays != null)
                            LogError($"Tag '{name}': the rule needs an existing activity template and at least one day, the tag has no rule.", null);
                        tag.ActivityTemplate = null;
                        tag.RepeatEveryDays = null;
                    }
                    else
                    {
                        tag.ActivityTemplate = template;
                        tag.RepeatEveryDays = dto.RepeatEveryDays;
                    }
                }
                db.SaveChanges();
                byName[tag.AppliesTo.Code + ":" + tag.Name] = tag;
            }
            catch (Exception ex)
            {
                LogError($"Import of Tag '{dto?.Name}' failed", ex);
            }
        }
        return byName;
    }

    private static DefaultActivity FindTemplateByNameOrKey(AppDatabase db, Dictionary<string, DefaultActivity> byKey, string nameOrKey)
    {
        if (string.IsNullOrWhiteSpace(nameOrKey)) return null;
        var value = nameOrKey.Trim();
        if (byKey != null && byKey.TryGetValue(value, out var found)) return found;
        if (Guid.TryParse(value, out var id))
        {
            var byId = In(db, db.DefaultActivitySet).FirstOrDefault(a => a.Id == id);
            if (byId != null) return byId;
        }
        return In(db, db.DefaultActivitySet).Where(a => a.Name == value).AsEnumerable()
            .OrderBy(a => a.Archived).FirstOrDefault();
    }

    private static readonly HashSet<string> EditBlockPromptKeys = new HashSet<string>(StringComparer.Ordinal);

    internal static string MapLegacyStepOperation(DefaultActivitySettingsDto dto, out string note)
    {
        note = null;
        var op = dto.StepOperation;
        var target = string.IsNullOrWhiteSpace(dto.ApplyTarget) ? null : dto.ApplyTarget;

        switch (op)
        {
            case "WRITE":
                if (target == "ACTIVITY_SUMMARY") { note = "legacy WRITE + ACTIVITY_SUMMARY imported as AI_CALL_SUMMARY."; return "AI_CALL_SUMMARY"; }
                if (target == "ACTIVITY_ASSESMENT") { note = "legacy WRITE + ACTIVITY_ASSESMENT imported as AI_ASSESSMENT."; return "AI_ASSESSMENT"; }
                note = "legacy WRITE imported as AI_WRITE.";
                return "AI_WRITE";
            case "FILL":
                note = "legacy FILL imported as DOCUMENT_FILL.";
                return "DOCUMENT_FILL";
            case "CAPTURE":
                note = "legacy CAPTURE imported as AUDIO_TRANSCRIPT.";
                return "AUDIO_TRANSCRIPT";
            case "APPLY":
                if (target == "DEAL_DESCRIPTION") { note = "legacy APPLY + DEAL_DESCRIPTION imported as PROPAGATE_DEAL_DESCRIPTION."; return "PROPAGATE_DEAL_DESCRIPTION"; }
                note = $"legacy APPLY with target '{target ?? "-"}' has no successor (DEAL_VALUE / DEAL_STAGE were removed) — step operation left unchanged.";
                return null;
            case "DELIVER":
            case "TRANSFORM":
            case "FREEZE":
                note = $"legacy {op} is retired — step operation left unchanged; reconfigure the step.";
                return null;
            default:
                if (target != null && target != "NONE")
                    note = $"applyTarget '{target}' is ignored — the role and the target are part of the step operation now.";
                return op;
        }
    }

    private static DocumentTemplate FindTemplateByTypeName(AppDatabase db, string typeName, Product product)
    {
        var candidates = In(db, db.DocumentTemplateSet).ToList()
            .Where(t => !t.Archived && string.Equals(t?.DocumentType?.Name, typeName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t.Order).ThenBy(t => t.Name)
            .ToList();

        return (product == null ? null
                : candidates.FirstOrDefault(t => t?.Product?.Id == product.Id))
            ?? candidates.FirstOrDefault(t => t?.Product == null);
    }

    private static T ResolveByKey<T>(Dictionary<string, T> byKey, string key, string ownerName, string fieldName) where T : class
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;

        if (byKey.TryGetValue(key, out var found))
            return found;

        LogError($"'{ownerName}': {fieldName} with key '{key}' was not found, the field left empty.", null);
        return null;
    }

    private static void SetIfResolved<T>(
        Dictionary<string, T> byKey,
        string key,
        string ownerName,
        string fieldName,
        Action<T> set) where T : class
    {
        if (string.IsNullOrWhiteSpace(key))
            return;

        if (byKey.TryGetValue(key, out var value) && value != null)
        {
            set(value);
            return;
        }

        LogError($"'{ownerName}': {fieldName} with key '{key}' was not found, the current value was kept.", null);
    }

    private static DefaultActivity ResolveActivityRef(
        AppDatabase db,
        Dictionary<string, DefaultActivity> byKey,
        string key,
        string ownerName,
        string fieldName)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;

        if (byKey.TryGetValue(key, out var found))
            return found;

        if (Guid.TryParse(key, out var id))
        {
            var byId = In(db, db.DefaultActivitySet).FirstOrDefault(a => a.Id == id);
            if (byId != null)
                return byId;
        }

        LogError($"'{ownerName}': {fieldName} with key '{key}' was not found (neither in the import nor in the DB), the field left empty.", null);
        return null;
    }

    private static DocumentTemplate ResolveTemplateRef(
        AppDatabase db,
        Dictionary<string, DocumentTemplate> byKey,
        string key,
        string ownerName,
        string fieldName)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;

        if (byKey != null && byKey.TryGetValue(key, out var found) && found != null)
            return found;

        if (Guid.TryParse(key, out var id))
        {
            var byId = In(db, db.DocumentTemplateSet).FirstOrDefault(t => t.Id == id);
            if (byId != null)
                return byId;
        }

        LogWarning($"'{ownerName}': {fieldName} with key '{key}' was not found (neither in the import nor in the DB), the document is left out of the rule.");
        return null;
    }
}
