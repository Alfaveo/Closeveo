namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Linq;

public static class ErpAdapters
{
    private static readonly Dictionary<string, ErpCapabilities> Known = new Dictionary<string, ErpCapabilities>(StringComparer.OrdinalIgnoreCase)
    {
#if PARTNER_CLIENTS
        [ErpTargets.AdapterFlowErp] = ErpCapabilities.CustomersOut | ErpCapabilities.ContactsOut | ErpCapabilities.CatalogueOut
            | ErpCapabilities.PriceListsOut | ErpCapabilities.PriceListsIn | ErpCapabilities.Orders | ErpCapabilities.Offers
            | ErpCapabilities.Subscriptions | ErpCapabilities.ChangesFeed | ErpCapabilities.Push | ErpCapabilities.InvoiceStatusIn,
#endif
        [ErpTargets.AdapterMoneyS4] = ErpCapabilities.CustomersOut | ErpCapabilities.PriceListsOut | ErpCapabilities.CatalogueIn
            | ErpCapabilities.EstablishmentsIn | ErpCapabilities.DeliveryNotesIn | ErpCapabilities.InvoiceStatusIn,
#if PARTNER_CLIENTS
        [ErpTargets.AdapterFaktApp] = ErpCapabilities.CustomersOut | ErpCapabilities.InvoicesOut | ErpCapabilities.RecurringOut
            | ErpCapabilities.InvoiceStatusIn | ErpCapabilities.Push,
#endif
#if PARTNER_CLIENTS
        [ErpTargets.AdapterMakej] = ErpCapabilities.Applications,
#endif
    };

    internal static Func<ErpTargetSpec, Action<ErpApiCall>, IErpAdapter> FactoryOverride = null;

    public static ErpCapabilities CapabilitiesOf(string adapter) =>
        adapter != null && Known.TryGetValue(adapter.Trim(), out var caps) ? caps : ErpCapabilities.None;

    public static ErpCapabilities CapabilitiesOf(ErpTargetSpec target) => target == null ? ErpCapabilities.None : CapabilitiesOf(target.Adapter);

    public static bool Can(ErpTargetSpec target, ErpCapabilities capability) =>
        target != null && (CapabilitiesOf(target) & capability) == capability;

    public static bool DealCan(AppDatabase db, Deal deal, ErpCapabilities capability)
    {
        try { return Can(ErpTargets.ForDeal(db, deal), capability); }
        catch (Exception) { return false; }
    }

    public static bool CompanyCan(AppDatabase db, Company company, ErpCapabilities capability)
    {
        try { return ErpTargets.ForCompany(db, company).Any(t => Can(t, capability)); }
        catch (Exception) { return false; }
    }

    public static IErpAdapter Create(ErpTargetSpec target, Action<ErpApiCall> log = null)
    {
        if (target == null)
            throw new BusinessException(App.Translations.Integrations.ThereErpTarget);
        if (FactoryOverride != null)
            return FactoryOverride(target, log) ?? throw new BusinessException(Texts.Format(App.Translations.Integrations.TargetHasAdapterRun, target.Label));
        if (!target.Enabled)
            throw new BusinessException(Texts.Format(App.Translations.Integrations.ErpTargetDisabledEnableErp, target.Label));

        switch ((target.Adapter ?? "").Trim().ToUpperInvariant())
        {
            case ErpTargets.AdapterFlowErp:
#if PARTNER_CLIENTS
                return new FlowErpConnector(FlowErpApiClient.ClientFor(target), target, log);
#else
                throw new BusinessException("This adapter requires optional partner libraries.");
#endif
            case ErpTargets.AdapterFaktApp:
#if PARTNER_CLIENTS
                return new FaktAppConnector(FaktAppApiClient.ClientFor(target), target, log);
#else
                throw new BusinessException("This adapter requires optional partner libraries.");
#endif
            case ErpTargets.AdapterMoneyS4:
                throw new BusinessException(Texts.Format(App.Translations.Integrations.TargetMoneySAdapterPart, target.Label));
            case ErpTargets.AdapterMakej:
#if PARTNER_CLIENTS
                return new MakejConnector(target, log);
#else
                throw new BusinessException("This adapter requires optional partner libraries.");
#endif
            default:
                throw new BusinessException(Texts.Format(App.Translations.Integrations.AdapterUnknown, target.Label, target.Adapter, string.Join(", ", ErpTargets.Adapters)));
        }
    }

    public static T Require<T>(IErpAdapter adapter, ErpTargetSpec target = null) where T : class, IErpAdapter
    {
        if (adapter is T typed && (adapter.Capabilities & CapabilityOf<T>()) != 0)
            return typed;
        var name = target?.Label ?? adapter?.SystemName ?? "(none)";
        throw new BusinessException(Texts.Format(App.Translations.Integrations.TargetCannot, name, VerbOf<T>()));
    }

    public static void RequireCapability(ErpTargetSpec target, ErpCapabilities capability, string verb)
    {
        if (!Can(target, capability))
            throw new BusinessException(Texts.Format(App.Translations.Integrations.TargetCannot, target?.Label ?? "(none)", verb));
    }

    private static ErpCapabilities CapabilityOf<T>()
    {
        var t = typeof(T);
        if (t == typeof(ICustomerSync)) return ErpCapabilities.CustomersOut;
        if (t == typeof(ICatalogueSync)) return ErpCapabilities.CatalogueOut;
        if (t == typeof(IPriceListSync)) return ErpCapabilities.PriceListsOut;
        if (t == typeof(IOrderDocuments)) return ErpCapabilities.Orders | ErpCapabilities.Offers;
        if (t == typeof(IInvoicing)) return ErpCapabilities.InvoicesOut;
        if (t == typeof(IChangesFeed)) return ErpCapabilities.ChangesFeed;
        if (t == typeof(IPushReceiver)) return ErpCapabilities.Push;
        if (t == typeof(IApplications)) return ErpCapabilities.Applications;

        if (t == typeof(IProjects)) return ErpCapabilities.Applications;
        return (ErpCapabilities)~0;
    }

    private static string VerbOf<T>()
    {
        var t = typeof(T);
        if (t == typeof(ICustomerSync)) return App.Translations.Integrations.VerbCreateCustomers;
        if (t == typeof(ICatalogueSync)) return App.Translations.Integrations.VerbHoldCatalogue;
        if (t == typeof(IPriceListSync)) return App.Translations.Integrations.VerbHoldPriceLists;
        if (t == typeof(IOrderDocuments)) return App.Translations.Integrations.VerbCreateOrdersOffers;
        if (t == typeof(IInvoicing)) return App.Translations.Integrations.VerbCreateInvoices;
        if (t == typeof(IChangesFeed)) return App.Translations.Integrations.VerbReportChanges;
        if (t == typeof(IPushReceiver)) return App.Translations.Integrations.VerbPushRecords;
        if (t == typeof(IApplications)) return App.Translations.Integrations.VerbCreateApplications;
        if (t == typeof(IProjects)) return App.Translations.Integrations.VerbCreateProjects;
        return App.Translations.Integrations.VerbDoThis;
    }

    public static string DescribeCapabilities(ErpCapabilities caps)
    {
        if (caps == ErpCapabilities.None)
            return App.Translations.Integrations.CapsNothing;
        return string.Join(", ", Enum.GetValues(typeof(ErpCapabilities)).Cast<ErpCapabilities>()
            .Where(c => c != ErpCapabilities.None && (caps & c) == c).Select(c => c.ToString()));
    }
}
