namespace Closeveo;

public static class YamlExportUtils
{

    private static string OmitDefault(string code, string defaultCode) =>
        string.IsNullOrWhiteSpace(code) || code == defaultCode ? null : code;

    internal static string AiModelKeyOf(AIModel m) => m == null ? null : SettingsKeyUtils.MakeKey(m.Name, m.Id);

    internal static AiModelDto ToAiModelDto(AIModel m) => new AiModelDto
    {
        Key = AiModelKeyOf(m),
        Id = m.Id,
        Name = m.Name,
        Model = m.Model,
        MaxTokens = m.MaxTokens,
        Temperature = m.Temperature,
        Thinking = m.Thinking,
        BackupModelKey = AiModelKeyOf(m.BackupModel),
    };

    private static List<string> DefaultActivitiesKeysOf(InquirySource l, Func<DefaultActivity, string> activityKey)
    {
        ICollection<DefaultActivity> list;
        try { list = l.DefaultActivities; }
        catch (NullReferenceException) { list = null; }

        var keys = (list ?? Enumerable.Empty<DefaultActivity>())
            .Where(a => a != null)
            .Select(activityKey)
            .Where(k => k != null)
            .ToList();
        return keys.Count > 0 ? keys : null;
    }

    public static SettingsExportDto BuildExport(AppDatabase db)
    {

        var tenant = TenantConfig.AmbientTenant(db) ?? throw new BusinessException(App.Translations.Tenancy.ChooseTenantSwitch);
        IQueryable<T> Own<T>(IQueryable<T> set) where T : class, ITenantOwned => Scope.OfTenant(db, tenant, set);
        var aiModels = db.AIModelSet.ToList();
        var prompts = Own(db.PromptSettingSet).ToList();
        var products = Own(db.ProductSet).ToList();
        var productIds = new HashSet<Guid>(products.Select(p => p.Id));
        var activities = Own(db.DefaultActivitySet).ToList();
        var inquirySources = Own(db.InquirySourceSet).ToList();
        var dealSettings = Own(db.DealSettingSet).ToList();
        var stageCriteria = Own(db.StageCriterionSet).ToList();
        var tags = Own(db.TagSet).ToList();
        var priceTiers = db.PriceTierSet.ToList().Where(t => t.Product != null && productIds.Contains(t.Product.Id)).ToList();
        var tierIds = new HashSet<Guid>(priceTiers.Select(t => t.Id));
        var priceItems = db.PriceItemSet.ToList().Where(i => i.PriceTier != null && tierIds.Contains(i.PriceTier.Id)).ToList();

        string PromptKey(PromptSetting p) => p == null ? null : SettingsKeyUtils.MakeKey(p.Name, p.Id);
        string ProductKey(Product p) => p == null ? null : SettingsKeyUtils.MakeKey(p.Name, p.Id);
        string ActivityKey(DefaultActivity a) => a == null ? null : SettingsKeyUtils.MakeKey(a.Name, a.Id);
        string InquirySourceKey(InquirySource l) => l == null ? null : SettingsKeyUtils.MakeKey(l.Name, l.Id);
        string DealSettingKey(DealSetting d) => d == null ? null : SettingsKeyUtils.MakeKey(d.Name, d.Id);
        string PriceTierKey(PriceTier t) => t == null ? null : SettingsKeyUtils.MakeKey(t.Name, t.Id);
        string PriceItemKey(PriceItem i) => i == null ? null : SettingsKeyUtils.MakeKey(i.Name, i.Id);
        string DocumentTemplateKey(DocumentTemplate t) => t == null ? null : SettingsKeyUtils.MakeKey(t.Name, t.Id);

        return new SettingsExportDto
        {
            FormatVersion = SettingsFormat.Current,
            EnumOptions = BuildEnumOptions(),
            Tenants = TenantSettingsYaml.ExportTenants(db).Where(t => t.Code == tenant.Code).ToList(),
            ErpTargets = TenantSettingsYaml.ExportErpTargets(db).Where(t => t.Tenant == tenant.Code).ToList(),
            AiModels = aiModels.Select(ToAiModelDto).ToList(),
            PromptSettings = prompts.Select(p => new PromptSettingDto
            {
                Key = PromptKey(p),
                Id = p.Id,
                Name = p.Name,
                AiModelKey = AiModelKeyOf(AiService.SafeAiModel(p)),
                DefaultPromptFor = OmitDefault(p.DefaultPromptFor?.Code, "NONE"),
                Prompt = p.Prompt,
                Archived = p.Archived,
                ProductKey = ProductKey(p.Product),
            }).ToList(),

            Products = products.Select(p =>
            {
                var (cssName, cssContent) = ReadCssDocument(p);
                return new ProductSettingsDto
                {
                    Key = ProductKey(p),
                    Id = p.Id,
                    Name = p.Name,
                    DealSummaryPromptKey = PromptKey(p.DealSummaryPrompt),
                    ParentProductKey = ProductKey(p.ParentProduct),
                    Currency = p.Currency?.Code,
                    RepPicksPriceItems = p.RepPicksPriceItems ? true : (bool?)null,
                    OtherProcessProduct = OtherProcessProductCode(p),
                    ErpTarget = p.ErpTarget?.Code,
                    Tenant = p.Tenant?.Code,
                    DeliveryApp = DeliveryAppText(p),
                    PriceTiers = MapPriceTiers(p, priceTiers, priceItems, PriceTierKey, PriceItemKey),
                    ProductCSSFileName = cssName,
                    ProductCSSFileContent = cssContent,
                    Logo = ReadBinaryDocument(p, p.Logo, "logo"),
                    RefLogo = ReadBinaryDocument(p, p.RefLogo, "references logo"),
                };
            }).ToList(),

            DocumentTemplates = Own(db.DocumentTemplateSet).ToList().Select(t => new DocumentTemplateDto
            {
                Key = SettingsKeyUtils.MakeKey(t.Name, t.Id),
                Id = t.Id,
                Name = t.Name,
                DocumentType = t.DocumentType?.Name,
                ProductKey = ProductKey(t.Product),
                Body = t.Body,
                NumberPrefix = t.NumberPrefix,
                Signable = t.Signable ? true : (bool?)null,
                ProductSection = t.ProductSection ? true : (bool?)null,
                Order = t.Order,
                Archived = t.Archived,
                FillPromptKey = PromptKey(t.FillPrompt),
                BriefPromptKey = PromptKey(t.BriefPrompt),
                FillInput = OmitDefault(t.FillInput?.Code, "NONE"),
                DefaultOwnerName = t.DefaultOwner?.Name,
                DocumentRules = MapDocumentRules(t, ActivityKey, DocumentTemplateKey),
            }).ToList(),

            DefaultActivities = activities.Select(a => new DefaultActivitySettingsDto
            {
                Key = ActivityKey(a),
                Id = a.Id,
                Name = a.Name,
                Type = a.Type?.Code,
                Description = a.Description,
                ApiUrl = a.ApiUrl,
                ApiPayload = a.ApiPayload,
                EmailSubject = a.EmailSubject,
                DefaultActivityState = a.DefaultActivityState?.Code,
                DaysOffset = a.DaysOffset,
                ExpectedDuration = a.ExpectedDuration > 0 ? a.ExpectedDuration : (long?)null,
                Favorite = a.Favorite ? true : (bool?)null,
                StepKey = StepKeyOf(a),
                Archived = a.Archived,

                StepOperation = OmitDefault(a.StepOperation?.Code, "NONE"),
                StepVisibility = OmitDefault(a.StepVisibility?.Code, "BUSINESS"),
                StepInputSource = OmitDefault(a.StepInputSource?.Code, "NONE"),
                PersonalizeByEdits = a.PersonalizeByEdits ? true : (bool?)null,
                DocumentTemplateKey = DocumentTemplateKey(a.DocumentTemplate),
                AutoComplete = a.AutoComplete ? true : (bool?)null,
                ImplicitStep = a.ImplicitStep ? true : (bool?)null,
                ImplicitAfterTypes = a.ImplicitStep
                    ? (a.ImplicitAfterType ?? Enumerable.Empty<ActivityType>()).Select(t => t.Code).ToList()
                    : null,
                InputPromptKey = PromptKey(a.InputPrompt),
                OutputPromptKey = PromptKey(a.OutputPrompt),
                ProductKey = ProductKey(a.Product),
                DefaultAssignmentToName = a.DefaultAssignmentTo?.Name,
                ActivityResultConfig = MapResultConfig(a.ActivityRules, ActivityKey, DocumentTemplateKey),
            }).ToList(),

            LeadSettings = inquirySources.Select(l => new InquirySourceDto
            {
                Key = InquirySourceKey(l),
                Id = l.Id,
                Name = l.Name,
                DefaultActivitiesKeys = DefaultActivitiesKeysOf(l, ActivityKey),
                ProductKey = ProductKey(l.Product),
                DefaultUserName = l.DefaultUser?.Name,
                Notify = l.NotifyOwner,
                Archived = l.Archived,
            }).ToList(),

            DealSettings = dealSettings.Select(d => new DealSettingDto
            {
                Key = DealSettingKey(d),
                Id = d.Id,
                Name = d.Name,
                ProductKey = ProductKey(d.Product),
                DealStage = d.DealStage?.Code,
                Archived = d.Archived,
                DefaultActivityKey = ActivityKey(d.DefaultActivity),
            }).ToList(),

            StageCriteria = MapStageCriteria(stageCriteria, c => SettingsKeyUtils.MakeKey(c.Name, c.Id), ProductKey),

            Tags = tags.OrderBy(t => t.Name).Select(t => new TagDto
            {
                Id = t.Id,
                Name = t.Name,
                AppliesTo = t.AppliesTo?.Code,
                Colour = t.Colour?.Code,
                ActivityTemplate = t.ActivityTemplate?.Name,
                RepeatEveryDays = t.RepeatEveryDays,
            }).ToList(),
        };
    }

    public static SettingsExportDto BuildExportForProduct(AppDatabase db, Guid productId)
    {
        var product = db.ProductSet.FirstOrDefault(p => p.Id == productId);
        if (product == null)
            return null;

        var root = ProductFamilyUtils.Root(product);
        var family = db.ProductSet.ToList()
            .Where(p => ProductFamilyUtils.Root(p)?.Id == root.Id)
            .ToList();
        var familyIds = new HashSet<Guid>(family.Select(p => p.Id));

        var activities = db.DefaultActivitySet.AsEnumerable()
            .Where(a => a.Product != null && familyIds.Contains(a.Product.Id))
            .ToList();

        var inquirySources = db.InquirySourceSet.AsEnumerable()
            .Where(l => l.Product != null && familyIds.Contains(l.Product.Id))
            .ToList();
        var dealSettings = db.DealSettingSet.AsEnumerable()
            .Where(d => d.Product != null && familyIds.Contains(d.Product.Id))
            .ToList();
        var priceTiers = db.PriceTierSet.AsEnumerable()
            .Where(t => t.Product != null && familyIds.Contains(t.Product.Id))
            .ToList();
        var priceTierIds = new HashSet<Guid>(priceTiers.Select(t => t.Id));
        var priceItems = db.PriceItemSet.AsEnumerable()
            .Where(i => i.PriceTier != null && priceTierIds.Contains(i.PriceTier.Id))
            .ToList();

        var familyTemplates = db.DocumentTemplateSet.ToList()
            .Where(t => t.Product == null || family.Any(p => p.Id == t.Product.Id))
            .ToList();
        var familyTemplateIds = new HashSet<Guid>(familyTemplates.Select(t => t.Id));

        var relevantPrompts = new HashSet<PromptSetting>();
        foreach (var familyProduct in family)
        {
            if (familyProduct.DealSummaryPrompt != null) relevantPrompts.Add(familyProduct.DealSummaryPrompt);
        }
        foreach (var a in activities)
        {

            if (a.InputPrompt != null) relevantPrompts.Add(a.InputPrompt);
            if (a.OutputPrompt != null) relevantPrompts.Add(a.OutputPrompt);
        }
        foreach (var t in familyTemplates)
        {
            if (t.FillPrompt != null) relevantPrompts.Add(t.FillPrompt);
            if (t.BriefPrompt != null) relevantPrompts.Add(t.BriefPrompt);
        }
        string PromptKey(PromptSetting p) => p == null ? null : p.Id.ToString();
        string ProductKey(Product p) => p == null ? null : p.Id.ToString();
        string ActivityKey(DefaultActivity a) => a == null ? null : a.Id.ToString();
        string DocumentTemplateKey(DocumentTemplate t) => t == null ? null : t.Id.ToString();

        string ExportedDocumentTemplateKey(DefaultActivity a)
        {
            var template = SafeDocumentTemplate(a);
            if (template == null)
                return null;

            if (familyTemplateIds.Contains(template.Id))
                return DocumentTemplateKey(template);

            App.Log.Warning($"Export of product '{root.Name}': step '{a.Name}' pins the document template "
                + $"'{template.Name}', which belongs to another product family and is therefore not part of "
                + "this file. The reference is left out so the import cannot hit an unresolvable key - move "
                + "the template into this family, or make it shared (no product), if the step needs it after "
                + "the import.");
            return null;
        }

        return new SettingsExportDto
        {
            FormatVersion = SettingsFormat.Current,
            EnumOptions = BuildEnumOptions(),

            AiModels = relevantPrompts
                .Select(AiService.SafeAiModel)
                .Where(m => m != null)
                .GroupBy(m => m.Id)
                .Select(g => ToAiModelDto(g.First()))
                .ToList(),

            PromptSettings = relevantPrompts.Select(p => new PromptSettingDto
            {
                Key = PromptKey(p),
                Id = p.Id,
                Name = p.Name,
                AiModelKey = AiModelKeyOf(AiService.SafeAiModel(p)),
                DefaultPromptFor = OmitDefault(p.DefaultPromptFor?.Code, "NONE"),
                Prompt = p.Prompt,
                Archived = p.Archived,
                ProductKey = ProductKey(p.Product),
            }).ToList(),

            Products = family.Select(familyProduct =>
            {
                var (cssName, cssContent) = ReadCssDocument(familyProduct);
                return new ProductSettingsDto
                {
                    Key = ProductKey(familyProduct),
                    Id = familyProduct.Id,
                    Name = familyProduct.Name,
                    DealSummaryPromptKey = PromptKey(familyProduct.DealSummaryPrompt),
                    ParentProductKey = ProductKey(familyProduct.ParentProduct),
                    Currency = familyProduct.Currency?.Code,
                    RepPicksPriceItems = familyProduct.RepPicksPriceItems ? true : (bool?)null,
                    OtherProcessProduct = OtherProcessProductCode(familyProduct),
                    ErpTarget = familyProduct.ErpTarget?.Code,
                    Tenant = familyProduct.Tenant?.Code,
                    DeliveryApp = DeliveryAppText(familyProduct),
                    PriceTiers = MapPriceTiers(familyProduct, priceTiers, priceItems,
                        t => t.Id.ToString(), i => i.Id.ToString()),
                    ProductCSSFileName = cssName,
                    ProductCSSFileContent = cssContent,
                    Logo = ReadBinaryDocument(familyProduct, familyProduct.Logo, "logo"),
                    RefLogo = ReadBinaryDocument(familyProduct, familyProduct.RefLogo, "references logo"),
                };
            }).ToList(),

            DocumentTemplates = familyTemplates
                .Select(t => new DocumentTemplateDto
                {
                    Key = DocumentTemplateKey(t),
                    Id = t.Id,
                    Name = t.Name,
                    DocumentType = t.DocumentType?.Name,
                    ProductKey = ProductKey(t.Product),
                    Body = t.Body,
                    NumberPrefix = t.NumberPrefix,
                    Signable = t.Signable ? true : (bool?)null,
                    ProductSection = t.ProductSection ? true : (bool?)null,
                    Order = t.Order,
                    Archived = t.Archived,
                    FillPromptKey = PromptKey(t.FillPrompt),
                    BriefPromptKey = PromptKey(t.BriefPrompt),
                    FillInput = OmitDefault(t.FillInput?.Code, "NONE"),
                    DefaultOwnerName = t.DefaultOwner?.Name,
                    DocumentRules = MapDocumentRules(t, ActivityKey, DocumentTemplateKey),
                }).ToList(),

            DefaultActivities = activities.Select(a => new DefaultActivitySettingsDto
            {
                Key = ActivityKey(a),
                Id = a.Id,
                Name = a.Name,
                Type = a.Type?.Code,
                Description = a.Description,
                ApiUrl = a.ApiUrl,
                ApiPayload = a.ApiPayload,
                EmailSubject = a.EmailSubject,
                DefaultActivityState = a.DefaultActivityState?.Code,
                DaysOffset = a.DaysOffset,
                ExpectedDuration = a.ExpectedDuration > 0 ? a.ExpectedDuration : (long?)null,
                Favorite = a.Favorite ? true : (bool?)null,
                StepKey = StepKeyOf(a),
                Archived = a.Archived,

                StepOperation = OmitDefault(a.StepOperation?.Code, "NONE"),
                StepVisibility = OmitDefault(a.StepVisibility?.Code, "BUSINESS"),
                StepInputSource = OmitDefault(a.StepInputSource?.Code, "NONE"),
                PersonalizeByEdits = a.PersonalizeByEdits ? true : (bool?)null,
                DocumentTemplateKey = ExportedDocumentTemplateKey(a),
                AutoComplete = a.AutoComplete ? true : (bool?)null,
                ImplicitStep = a.ImplicitStep ? true : (bool?)null,
                ImplicitAfterTypes = a.ImplicitStep
                    ? (a.ImplicitAfterType ?? Enumerable.Empty<ActivityType>()).Select(t => t.Code).ToList()
                    : null,
                InputPromptKey = PromptKey(a.InputPrompt),
                OutputPromptKey = PromptKey(a.OutputPrompt),
                ProductKey = ProductKey(a.Product),
                DefaultAssignmentToName = a.DefaultAssignmentTo?.Name,
                ActivityResultConfig = MapResultConfig(a.ActivityRules, ActivityKey, DocumentTemplateKey),
            }).ToList(),

            LeadSettings = inquirySources.Select(l => new InquirySourceDto
            {
                Key = SettingsKeyUtils.MakeKey(l.Name, l.Id),
                Id = l.Id,
                Name = l.Name,
                DefaultActivitiesKeys = DefaultActivitiesKeysOf(l, ActivityKey),
                ProductKey = ProductKey(l.Product),
                DefaultUserName = l.DefaultUser?.Name,
                Notify = l.NotifyOwner,
                Archived = l.Archived,
            }).ToList(),

            DealSettings = dealSettings.Select(d => new DealSettingDto
            {
                Key = SettingsKeyUtils.MakeKey(d.Name, d.Id),
                Id = d.Id,
                Name = d.Name,
                ProductKey = ProductKey(d.Product),
                DealStage = d.DealStage?.Code,
                Archived = d.Archived,
                DefaultActivityKey = ActivityKey(d.DefaultActivity),
            }).ToList(),

            StageCriteria = MapStageCriteria(
                db.StageCriterionSet.ToList().Where(c => c.Product != null && familyIds.Contains(c.Product.Id)),
                c => SettingsKeyUtils.MakeKey(c.Name, c.Id), ProductKey),
        };
    }

    private static List<StageCriterionDto> MapStageCriteria(IEnumerable<StageCriterion> criteria,
        Func<StageCriterion, string> keyOf, Func<Product, string> productKey)
        => criteria
            .OrderBy(c => c.DealStage?.Code, StringComparer.Ordinal).ThenBy(c => c.Order).ThenBy(c => c.Name, StringComparer.Ordinal).ThenBy(c => c.Id)
            .Select(c => new StageCriterionDto
            {
                Key = keyOf(c),
                Id = c.Id,
                Name = c.Name,
                CriterionKey = string.IsNullOrWhiteSpace(c.Key) ? null : c.Key,
                Question = c.Question,
                ProductKey = productKey(c.Product),
                DealStage = c.DealStage?.Code,
                Required = c.Required,
                Order = c.Order,
                Archived = c.Archived,
            }).ToList();

    private static List<PriceTierDto> MapPriceTiers(
        Product product,
        IEnumerable<PriceTier> allTiers,
        IEnumerable<PriceItem> allItems,
        Func<PriceTier, string> tierKey,
        Func<PriceItem, string> itemKey)
    {
        return allTiers
            .Where(t => t.Product?.Id == product.Id)
            .OrderBy(t => t.Order)
            .ThenBy(t => t.Name)
            .Select(t => new PriceTierDto
            {
                Key = tierKey(t),
                Name = t.Name,
                Order = t.Order,
                Archived = t.Archived,
                DeliveryApp = DeliveryAppText(t),
                PriceItems = allItems
                    .Where(i => i.PriceTier?.Id == t.Id)
                    .OrderBy(i => i.Order)
                    .ThenBy(i => i.Name)
                    .ThenBy(i => i.Id)
                    .Select(i => new PriceItemDto
                    {
                        Key = itemKey(i),
                        Name = i.Name,
                        PriceItemType = i.PriceItemType?.Code,
                        Price = i.Price,
                        From = i.From,
                        To = i.To,
                        Count = i.Count,
                        Order = i.Order,
                        Optional = i.Optional,
                        Recurring = i.Recurring,
                        OrderGroup = i.OrderGroup,
                        BillingMonths = i.BillingMonths,
                        ErpAsOffer = i.ErpAsOffer,
                        InvoiceOnCompletion = i.InvoiceOnCompletion,
                        Unit = string.IsNullOrWhiteSpace(i.Unit) ? null : i.Unit,
                        Delivery = DeliveryText(i),
                        Description = i.Description,
                    }).ToList(),
            }).ToList();
    }

    private static string DeliveryAppText(Product p) { var v = ErpDelivery.AppOf(Safe(() => p.DeliveredIn)); return v.Length == 0 ? null : v; }
    private static string DeliveryAppText(PriceTier t) { var v = ErpDelivery.AppOf(Safe(() => t.DeliveredIn)); return v.Length == 0 ? null : v; }
    private static string DeliveryText(PriceItem i) { var v = ErpDelivery.KindOf(Safe(() => i.DeliveryKind)); return v == ErpDelivery.None ? null : v; }
    private static T Safe<T>(Func<T> read) where T : class { try { return read(); } catch (Exception) { return null; } }

    private static List<DocumentRuleDto> MapDocumentRules(DocumentTemplate template, Func<DefaultActivity, string> activityKey,
        Func<DocumentTemplate, string> templateKey) =>
        (template.DocumentRules ?? Enumerable.Empty<DocumentRule>()).OrderBy(r => r.DocumentStatus?.Code, StringComparer.Ordinal).Select(r => new DocumentRuleDto
        {
            DocumentStatus = r.DocumentStatus?.Code,
            MoveToNextStage = OmitDefault(r.MoveToNextStage?.Code, "0NONE"),
            NextActivitiesKeys = (r.NextActivities ?? Enumerable.Empty<DefaultActivity>()).Select(activityKey).Where(k => k != null).ToList(),
            NextTemplatesKeys = (r.NextTemplates ?? Enumerable.Empty<DocumentTemplate>()).Select(templateKey).Where(k => k != null).ToList(),
        }).ToList();

    private static List<ActivityResultConfigDto> MapResultConfig(
        IEnumerable<ActivityRules> config, Func<DefaultActivity, string> activityKey, Func<DocumentTemplate, string> templateKey)
    {
        if (config == null)
            return new List<ActivityResultConfigDto>();

        return config.Select(c => new ActivityResultConfigDto
        {
            ActivityState = c.ActivityState?.Code,
            MoveToNextStage = c.MoveToNextStage?.Code,
            DefaultActivityKey = activityKey(c.DefaultActivity),
            DefaultActivitiesKeys = c.NextActivities?
                .Select(activityKey)
                .Where(k => k != null)
                .ToList() ?? new List<string>(),
            NextTemplatesKeys = (c.NextTemplates ?? Enumerable.Empty<DocumentTemplate>())
                .Where(t => t != null)
                .Select(templateKey)
                .Where(k => k != null)
                .ToList(),
        }).ToList();
    }

    private static DocumentTemplate SafeDocumentTemplate(DefaultActivity a)
    {
        try { return a?.DocumentTemplate; }
        catch (NullReferenceException) { return null; }
    }

    private static (string fileName, string content) ReadCssDocument(Product p)
    {

        try
        {
            if (p?.ProductCSSFile == null || !p.ProductCSSFile.HasAnyRevision())
                return (null, null);

            var rev = p.ProductCSSFile.GetLatestRevision();
            var content = System.Text.Encoding.UTF8.GetString(rev.Content);
            return (rev.FileName, content);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"Export: the stylesheet of product '{p?.Name}' cannot be read ({ex.Message}), left out of the file.");
            return (null, null);
        }
    }

    private static ProductFileDto ReadBinaryDocument(Product p, Jetveo.Runtime.Api.Documents.IDocument document, string label)
    {
        try
        {
            if (document == null || !document.HasAnyRevision())
                return null;
            var rev = document.GetLatestRevision();
            if (rev.Content == null || rev.Content.Length > ProductFileDto.MaxBytes)
            {
                App.Log.Warning($"Export: the {label} of product '{p?.Name}' is over {ProductFileDto.MaxBytes} B, left out of the file.");
                return null;
            }
            return ProductFileDto.From(rev.FileName, rev.Content);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"Export: the {label} of product '{p?.Name}' cannot be read ({ex.Message}), left out of the file.");
            return null;
        }
    }

    private static string OtherProcessProductCode(Product p)
        => p == null || p.ParentProduct != null ? null : (p.OtherProcessProduct ?? ProductPlacement.LINKED_DEAL).Code;

    internal static string StepKeyOf(DefaultActivity a)
    {
        var key = StepKeys.Normalize(a?.Key);
        return key.Length == 0 ? null : key;
    }

    private static Dictionary<string, List<string>> BuildEnumOptions()
    {
        return new Dictionary<string, List<string>>
        {
            ["defaultPromptFor"] = DefaultPromptFor.AllEntries.Select(x => x.Code).ToList(),
            ["activityType"] = ActivityType.AllEntries.Select(x => x.Code).ToList(),
            ["dealStage"] = DealStage.AllEntries.Select(x => x.Code).ToList(),
            ["activityState"] = ActivityState.AllEntries.Select(x => x.Code).ToList(),
            ["priceItemType"] = PriceItemType.AllEntries.Select(x => x.Code).ToList(),
            ["currency"] = Currency.AllEntries.Select(x => x.Code).ToList(),
            ["otherProcessProduct"] = ProductPlacement.AllEntries.Select(x => x.Code).ToList(),
        };
    }

    public static string SerializeToYaml(SettingsExportDto export)
    {
        var serializer = new YamlDotNet.Serialization.SerializerBuilder()
            .WithNamingConvention(YamlDotNet.Serialization.NamingConventions.CamelCaseNamingConvention.Instance)
            .Build();

        return serializer.Serialize(export);
    }

    public static byte[] BuildExportFileContent(AppDatabase db, out SettingsExportDto export)
    {
        export = BuildExport(db);
        LintWidgets(export);
        var yaml = SerializeToYaml(export);
        return System.Text.Encoding.UTF8.GetBytes(yaml);
    }

    private static void LintWidgets(SettingsExportDto export)
    {
        int problems = 0;

        foreach (var a in export.DefaultActivities)
        {
            var isMail = a.Type == ActivityType.OutgoingEmail.Code || a.Type == ActivityType.IncomingEmail.Code;
            if (isMail && WidgetGuard.ContainsWidget(a.Description))
            {
                App.Log.Error($"Activity '{a.Name}' is of type {a.Type} and contains an interactive block, the e-mail body "
                    + "is sent to the customer. Remove the block.");
                problems++;
            }
            foreach (var p in WidgetGuard.Validate(a.Description))
            {
                App.Log.Warning($"Activity '{a.Name}': {p}");
                problems++;
            }
        }

        foreach (var t in export.DocumentTemplates ?? new List<DocumentTemplateDto>())
        {
            if (!WidgetGuard.ContainsWidget(t.Body)) continue;
            App.Log.Error($"Document template '{t.Name}': the template body contains an interactive block; "
                + "the document goes to the customer and into the PDF. Remove the block.");
            problems++;
        }

        if (problems == 0)
            App.Log.Info("Interactive block check: nothing found.");
    }
}
