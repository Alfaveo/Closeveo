namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

public static class ErpInvoicing
{
    public const string KindRecurring = "RECURRING";
    public const string PlanActive = "ACTIVE";
    public const string PlanEnded = "ENDED";
    public const string OneOffSuffix = "ONE";
    public const string PaidState = "PAID";
    public const string UnpaidState = "UNPAID";

    public static string PeriodSuffix(DateTime start, int months) => ErpPeriod.Suffix(start, months);

    public sealed class Result
    {
        public bool AlreadyDone;
        public int Created;
        public string Message = "";
        public string Summary = "";
    }

    public static Result OneOff(AppDatabase db, Deal deal, ErpTargetSpec target, IErpAdapter adapter, DateTime today)
    {
        if (deal == null)
            throw new BusinessException(App.Translations.Integrations.ThereDealInvoice);
        var company = deal.Company ?? throw new BusinessException(Texts.Format(App.Translations.Integrations.DealHasCompanyNobodyInvoice, ErpMapper.DealLabel(deal)));
        var invoicing = ErpAdapters.Require<IInvoicing>(adapter, target);
        var system = adapter.SystemName;

        var key = $"{deal.Id}:{OneOffSuffix}";
        var existing = ErpLedger.Find(db, system, ErpLedger.KindInvoice, key);
        if (existing != null)
            return new Result { AlreadyDone = true, Message = Texts.Format(App.Translations.Integrations.InvAlreadyOneOff, ErpMapper.DealLabel(deal), target.Label, Label(existing.ErpNumber, existing.ErpId), existing.State) };

        var lines = OneOffLines(db, deal);
        if (lines.Count == 0)
            return new Result { Message = Texts.Format(App.Translations.Integrations.InvNoOneOffLine, ErpMapper.DealLabel(deal)) };

        var currency = CurrencyOf(deal);
        var customer = EnsureCustomer(db, deal, company, target, adapter, currency);
        var request = new ErpInvoiceRequest
        {
            ExternalId = ErpExternalId.Of(ErpLedger.KindInvoice, key),
            CustomerId = customer.CompanyId,
            CustomerExternalId = ErpExternalId.Of(ErpLedger.KindCompany, company.Id.ToString()),
            Customer = ErpMapper.Company(company, null, currency),
            Currency = currency,
            IssueDate = today.Date,
            DueDate = today.Date.AddDays(DueDays(company, target)),
            Description = $"{ErpMapper.DealLabel(deal)} {deal.Name}".Trim(),
            VatRate = target.DefaultVatRate,
            VatApplicable = VatApplicable(company, target),
            Lines = lines.Select(l => InvoiceLine(l, l.Name, currency)).ToList(),
        };
        if (!request.VatApplicable)
            request.Note = Texts.InLanguage(request.Customer?.Language, () => App.Translations.Integrations.InvReverseCharge);

        var created = invoicing.CreateInvoice(request);
        var detail = Describe(created, request.DueDate);
        ErpLedger.Record(db, system, ErpLedger.KindInvoice, key, created.Id, deal, company, code: currency, number: created.Number ?? "",
            state: string.IsNullOrEmpty(created.Status) ? UnpaidState : created.Status, detail: detail);

        var summary = JsonSerializer.Serialize(new { invoiceId = created.Id, number = created.Number, total = created.Total, lines = lines.Select(l => l.Name).ToList(), target = target.Code, issuedAt = DateTime.Now.ToString("s") });
        return new Result
        {
            Created = 1,
            Message = Texts.Format(App.Translations.Integrations.InvIssued, ErpMapper.DealLabel(deal), Label(created.Number, created.Id), lines.Count, created.Total.ToString("#,##0.##", CultureInfo.InvariantCulture), currency, target.Label),
            Summary = summary,
        };
    }

    public static Result StartRecurring(AppDatabase db, Deal deal, ErpTargetSpec target, IErpAdapter adapter, DateTime today)
    {
        if (deal == null)
            throw new BusinessException(App.Translations.Integrations.ThereDealInvoice);
        if (deal.Company == null)
            throw new BusinessException(Texts.Format(App.Translations.Integrations.DealHasCompanyNobodyInvoice, ErpMapper.DealLabel(deal)));
        ErpAdapters.Require<IInvoicing>(adapter, target);
        var system = adapter.SystemName;

        var items = db.DealItemSet.Where(i => i.Deal == deal).ToArray();
        var recurring = ErpMapper.OrderedLines(items.Select(ErpMapper.Line)).Where(l => l.Recurring).ToList();
        if (recurring.Count == 0)
            return new Result { Message = Texts.Format(App.Translations.Integrations.InvNoRecurringLine, ErpMapper.DealLabel(deal)) };

        var started = new List<string>();
        var kept = 0;
        foreach (var line in recurring)
        {
            var row = ErpLedger.Find(db, system, KindRecurring, line.LocalId);
            if (row != null && row.State == PlanActive)
            {
                kept++;
                continue;
            }
            var item = items.First(i => i.Id.ToString() == line.LocalId);
            var start = FirstPeriod(line, today);
            ErpLedger.Record(db, system, KindRecurring, line.LocalId, "", deal, deal.Company, code: line.Name, number: start.ToString("yyyy-MM-dd"),
                state: PlanActive, detail: DescribePlan(line, start));
            if (ErpMapper.DateOrNull(item.NextBilling) != start)
            {
                item.NextBilling = start;
                db.SaveChangesWithoutEventPropagation();
            }
            started.Add(Texts.Format(App.Translations.Integrations.InvLineFrom, line.Name, PeriodSuffix(start, line.BillingMonths)));
        }

        var summary = JsonSerializer.Serialize(new { plans = started, kept, target = target.Code, startedAt = DateTime.Now.ToString("s") });
        if (started.Count == 0)
            return new Result { AlreadyDone = true, Message = Texts.Format(App.Translations.Integrations.InvPlansRunning, ErpMapper.DealLabel(deal), kept, target.Label), Summary = summary };
        return new Result
        {
            Created = started.Count,
            Message = Texts.Format(App.Translations.Integrations.InvPlansStarted, ErpMapper.DealLabel(deal), started.Count, target.Label, string.Join(", ", started))
                + (kept > 0 ? " " + Texts.Format(App.Translations.Integrations.InvPlansAlreadyRunning, kept) : ""),
            Summary = summary,
        };
    }

    public static string RunDue(AppDatabase db, DateTime today)
    {
        var parts = new List<string>();
        foreach (var target in ErpTargets.Enabled(db).Where(t => t.Can(ErpCapabilities.RecurringOut)))
        {
            var due = ErpLedger.OfKind(db, target.System, KindRecurring).Where(r => r.State == PlanActive && IsDue(r, today)).ToList();
            if (due.Count == 0)
                continue;
            using var language = Texts.For(target.TenantEntity);
            try
            {
                var adapter = ErpAdapters.Create(target, ErpSync.HistoryWriter(db, null, null, target.Code, "invoicing"));
                var result = RunDue(db, target, adapter, today);
                parts.Add($"{target.Code}: {result.Message}");
            }
            catch (Exception ex)
            {
                App.Log.Error($"ErpInvoicing: the recurring run of {target.Code} failed", ex);
                parts.Add(Texts.Format(App.Translations.Integrations.ErpTargetFailed, target.Code, ex.Message));
            }
        }
        return parts.Count == 0 ? App.Translations.Integrations.InvNoneDue : string.Join("; ", parts);
    }

    public static Result RunDue(AppDatabase db, ErpTargetSpec target, IErpAdapter adapter, DateTime today)
    {
        var invoicing = ErpAdapters.Require<IInvoicing>(adapter, target);
        var system = adapter.SystemName;
        var issued = new List<string>();
        var failed = new List<string>();

        foreach (var plan in ErpLedger.OfKind(db, system, KindRecurring).Where(r => r.State == PlanActive && IsDue(r, today)).ToList())
        {
            var deal = plan.Deal;
            var item = Guid.TryParse(plan.LocalId, out var itemId) ? db.DealItemSet.FirstOrDefault(i => i.Id == itemId) : null;
            if (deal == null || item == null || deal.Company == null)
            {
                ErpLedger.Record(db, system, KindRecurring, plan.LocalId, plan.ErpId, state: PlanEnded, detail: App.Translations.Integrations.InvLineGone);
                continue;
            }
            var line = ErpMapper.Line(item);
            var months = line.BillingMonths;
            var start = PeriodStart(plan);
            try
            {
                var currency = CurrencyOf(deal);
                var customer = EnsureCustomer(db, deal, deal.Company, target, adapter, currency);

                var guard = 0;
                while (start.Date <= today.Date && guard++ < 36)
                {
                    var key = $"{deal.Id}:{start:yyyy-MM}:{item.Id}";
                    if (ErpLedger.Find(db, system, ErpLedger.KindInvoice, key) == null)
                    {
                        var name = $"{line.Name} {PeriodSuffix(start, months)}";
                        var request = new ErpInvoiceRequest
                        {
                            ExternalId = ErpExternalId.Of(ErpLedger.KindInvoice, key),
                            CustomerId = customer.CompanyId,
                            CustomerExternalId = ErpExternalId.Of(ErpLedger.KindCompany, deal.Company.Id.ToString()),
                            Customer = ErpMapper.Company(deal.Company, null, currency),
                            Currency = currency,
                            IssueDate = today.Date,
                            DueDate = today.Date.AddDays(DueDays(deal.Company, target)),
                            Description = $"{ErpMapper.DealLabel(deal)} {name}".Trim(),
                            VatRate = target.DefaultVatRate,
                            VatApplicable = VatApplicable(deal.Company, target),
                            Lines = { InvoiceLine(line, name, currency) },
                        };
                        if (!request.VatApplicable)
                            request.Note = Texts.InLanguage(request.Customer?.Language, () => App.Translations.Integrations.InvReverseCharge);
                        var created = invoicing.CreateInvoice(request);
                        ErpLedger.Record(db, system, ErpLedger.KindInvoice, key, created.Id, deal, deal.Company, code: currency, number: created.Number ?? "",
                            state: string.IsNullOrEmpty(created.Status) ? UnpaidState : created.Status, detail: Describe(created, request.DueDate, name));
                        issued.Add($"{Label(created.Number, created.Id)} {name}");
                    }
                    start = ErpPeriod.Next(start, months);
                    ErpLedger.Record(db, system, KindRecurring, plan.LocalId, plan.ErpId, number: start.ToString("yyyy-MM-dd"), detail: DescribePlan(line, start));
                    item.NextBilling = start;
                    db.SaveChangesWithoutEventPropagation();
                }
            }
            catch (ErpRetryableException ex)
            {
                ErpLedger.Fail(db, plan, ex.Message);
                failed.Add($"{line.Name}: {ex.Message}");
            }
            catch (BusinessException ex)
            {
                ErpLedger.Fail(db, plan, ex.Message);
                failed.Add($"{line.Name}: {ex.Message}");
            }
        }

        var message = issued.Count == 0 && failed.Count == 0 ? App.Translations.Integrations.InvNothingDue
            : (issued.Count > 0 ? Texts.Format(App.Translations.Integrations.InvIssuedCount, issued.Count, string.Join(", ", issued)) : "")
              + (failed.Count > 0 ? (issued.Count > 0 ? "; " : "") + Texts.Format(App.Translations.Integrations.InvPlansFailed, failed.Count, string.Join("; ", failed)) : "");
        return new Result { Created = issued.Count, Message = message, Summary = JsonSerializer.Serialize(new { issued, failed, target = target.Code, ranAt = DateTime.Now.ToString("s") }) };
    }

    public static int EndPlans(AppDatabase db, Deal deal, string system)
    {
        var ended = 0;
        foreach (var plan in ErpLedger.OfDeal(db, system, deal, KindRecurring).Where(r => r.State == PlanActive))
        {
            ErpLedger.Record(db, system, KindRecurring, plan.LocalId, plan.ErpId, state: PlanEnded, detail: plan.Detail + " - " + App.Translations.Integrations.InvEndedFromCrm);
            ended++;
        }
        return ended;
    }

    public static string Preview(AppDatabase db, Deal deal, ErpTargetSpec target, string operation, DateTime today)
    {
        if (deal == null)
            return App.Translations.Integrations.InvNoDeal;
        if (operation == ErpOperations.InvoiceOneOff)
        {
            var existing = ErpLedger.Find(db, target.System, ErpLedger.KindInvoice, $"{deal.Id}:{OneOffSuffix}");
            if (existing != null)
                return Texts.Format(App.Translations.Integrations.InvPreviewExists, target.Label, Label(existing.ErpNumber, existing.ErpId), existing.State);
            var lines = OneOffLines(db, deal);
            if (lines.Count == 0)
                return App.Translations.Integrations.InvPreviewNoOneOff;
            var total = lines.Sum(l => ErpMapper.Quantity(l) * ErpMapper.UnitPrice(l));
            return Texts.Format(App.Translations.Integrations.InvPreviewOneOff, target.Label, lines.Count, string.Join(", ", lines.Select(l => l.Name)), total.ToString("#,##0.##", CultureInfo.InvariantCulture), CurrencyOf(deal), DueDays(deal.Company, target));
        }
        var items = db.DealItemSet.Where(i => i.Deal == deal).ToArray();
        var recurring = ErpMapper.OrderedLines(items.Select(ErpMapper.Line)).Where(l => l.Recurring).ToList();
        if (recurring.Count == 0)
            return App.Translations.Integrations.InvPreviewNoRecurring;
        return Texts.Format(App.Translations.Integrations.InvPreviewRecurring, recurring.Count, target.Label, string.Join(", ", recurring.Select(l => Texts.Format(App.Translations.Integrations.InvLineFrom, l.Name, PeriodSuffix(FirstPeriod(l, today), l.BillingMonths)) + " " + (l.BillingMonths > 1 ? Texts.Format(App.Translations.Integrations.InvEveryMonths, l.BillingMonths) : App.Translations.Integrations.InvMonthly))));
    }

    private static List<ErpDealLine> OneOffLines(AppDatabase db, Deal deal) =>
        ErpMapper.OrderedLines(db.DealItemSet.Where(i => i.Deal == deal).ToArray().Select(ErpMapper.Line)).Where(l => !l.Recurring).ToList();

    private static ErpInvoiceLine InvoiceLine(ErpDealLine l, string name, string currency) => new ErpInvoiceLine
    {
        Name = name,
        Description = l.Description,
        Quantity = ErpMapper.Quantity(l),
        UnitPrice = ErpMapper.PeriodPrice(l),
        Unit = l.Unit,
        ExternalId = ErpExternalId.Of(ErpLedger.KindLine, l.LocalId),
    };

    private static ErpCustomerResult EnsureCustomer(AppDatabase db, Deal deal, Company company, ErpTargetSpec target, IErpAdapter adapter, string currency)
    {
        var system = adapter.SystemName;
        var row = ErpLedger.Find(db, system, ErpLedger.KindCompany, company.Id.ToString());
        if (row != null && !string.IsNullOrEmpty(row.ErpId))
            return new ErpCustomerResult { CompanyId = row.ErpId, CustomerId = row.ErpId };

        var customers = ErpAdapters.Require<ICustomerSync>(adapter, target);
        var choice = ErpMapper.Contacts(deal, db.ContactSet.Where(c => c.Company == company).ToList());
        var data = ErpMapper.Company(company, choice.Approver, currency);
        var upsert = new ErpCustomerUpsert
        {
            ExternalId = ErpExternalId.Of(ErpLedger.KindCompany, company.Id.ToString()),
            Data = data,
            Currency = currency,
            Contacts = choice.Contacts.Select(c => new ErpContactUpsert { ExternalId = ErpExternalId.Of(ErpLedger.KindContact, c.Local.Id.ToString()), Data = c.Data, SetRoles = true }).ToList(),
        };
        var result = customers.UpsertCustomer(upsert);
        ErpLedger.Record(db, system, ErpLedger.KindCompany, company.Id.ToString(), result.CompanyId, deal, company, fingerprint: data.Fingerprint());
        return result;
    }

    private static string CurrencyOf(Deal deal)
    {
        var code = ProductSettings.CurrencyCode(deal?.Product);
        if (string.IsNullOrWhiteSpace(code))
            throw new BusinessException(deal?.Product == null ? Texts.Format(App.Translations.Integrations.DealHasProductInvoiceNeeds, ErpMapper.DealLabel(deal)) : Texts.Format(App.Translations.Integrations.ProductHasCurrency, deal.Product.Name));
        return code.Trim().ToUpperInvariant();
    }

    private static int DueDays(Company company, ErpTargetSpec target) =>
        company != null && company.PaymentDueDays > 0 ? (int)company.PaymentDueDays : target.DefaultDueDays > 0 ? target.DefaultDueDays : 14;

    private static bool VatApplicable(Company company, ErpTargetSpec target)
    {
        var country = ErpMapper.CountryCode(company, null);
        var vat = (company?.VAT ?? "").Trim();
        if (country == null || country == "CZ" || vat.Length == 0)
            return true;
        return !EuCountries.Contains(country);
    }

    private static readonly HashSet<string> EuCountries = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "AT", "BE", "BG", "HR", "CY", "DK", "EE", "FI", "FR", "DE", "GR", "HU", "IE", "IT", "LV", "LT", "LU", "MT", "NL", "PL", "PT", "RO", "SK", "SI", "ES", "SE",
    };

    public static DateTime FirstPeriod(ErpDealLine line, DateTime today)
    {
        var next = line.NextBilling ?? line.ValidFrom;
        if (next.HasValue)
            return next.Value.Date;
        return new DateTime(today.Year, today.Month, 1).AddMonths(1);
    }

    private static DateTime PeriodStart(ErpLink plan) =>
        DateTime.TryParseExact(plan.ErpNumber, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : DateTime.MaxValue;

    private static bool IsDue(ErpLink plan, DateTime today) => PeriodStart(plan).Date <= today.Date;

    private static string DescribePlan(ErpDealLine line, DateTime next) =>
        $"{ErpMapper.Quantity(line).ToString("0.##", CultureInfo.InvariantCulture)} × {ErpMapper.PeriodPrice(line).ToString("0.##", CultureInfo.InvariantCulture)}"
        + (line.BillingMonths <= 1 ? " monthly" : $" every {line.BillingMonths} months") + $", next period {PeriodSuffix(next, line.BillingMonths)}";

    private static string Describe(ErpInvoiceResult created, DateTime due, string name = null) =>
        $"{Label(created.Number, created.Id)} {(string.IsNullOrEmpty(created.Status) ? UnpaidState : created.Status)}, {created.Total.ToString("#,##0.##", CultureInfo.InvariantCulture)}, due {due:d.M.yyyy}"
        + (string.IsNullOrEmpty(name) ? "" : $" - {name}");

    private static string Label(string number, string id) => string.IsNullOrWhiteSpace(number) ? (string.IsNullOrWhiteSpace(id) ? "(pending)" : id) : number;
    private static string Plural(int count, string noun) => ErpSync.Plural(count, noun);
}
