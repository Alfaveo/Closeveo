namespace Closeveo;

using System;
using System.Linq;

public static class DocumentsUi
{
    internal static string Join(params string[] parts)
        => string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()));

    internal static string Date(DateTime? date) => date.HasValue ? date.Value.ToShortDateString() : "";

    private static string DealWithCompany(Deal deal)
    {
        if (deal == null) return "";
        var company = deal.Company?.Name;
        return string.IsNullOrWhiteSpace(company) ? deal.Name : deal.Name + " (" + company.Trim() + ")";
    }

    public static IQueryable<GeneratedDocument> OfActivity(AppDatabase db, IBusinessContext ctx, Activity activity)
    {
        var visible = Scope.Documents(db.GeneratedDocumentSet, db, ctx);
        var deal = activity?.Deal;
        return deal != null ? visible.Where(d => d.Deal == deal) : visible.Where(d => false);
    }

    public static string Title(GeneratedDocument document)
    {
        if (document == null) return "";
        if (!string.IsNullOrWhiteSpace(document.Name)) return document.Name;
        return Texts.Format(App.Translations.Documents.DocumentName, document.DocumentNumber ?? "");
    }

    public static string Subtitle(GeneratedDocument document)
    {
        if (document == null) return "";
        return Join(
            document.DocumentNumber,
            DealWithCompany(document.Deal),
            document.DocumentStatus?.Name,
            document.SignatureDate.HasValue ? Texts.Format(App.Translations.DokumentyUi.Signed, Date(document.SignatureDate)) : "");
    }

    public static string CreateSubtitle(GeneratedDocument document)
    {
        if (document == null) return "";
        if (document.Deal != null) return DealWithCompany(document.Deal);
        return document.DocumentType?.Name ?? "";
    }

    public static string PublicTitle(GeneratedDocument document) =>
        DocumentFlow.IsPublished(document) ? Title(document) : App.Translations.Documents.PublicTitle;

    public static string PublicSubtitle(GeneratedDocument document)
    {
        if (!DocumentFlow.IsPublished(document)) return "";
        return Join(
            document.DocumentNumber,
            document.Tenant?.Name,
            Date(document.DateCreated),
            document.SignatureDate.HasValue ? Texts.Format(App.Translations.DokumentyUi.Signed, Date(document.SignatureDate)) : "");
    }

    public static IQueryable<GeneratedDocument> DraftsOf(AppDatabase db, IBusinessContext ctx)
    {
        var me = UserUtils.CurrentAppUser(db, ctx.User);
        if (me == null) return db.GeneratedDocumentSet.Where(d => false);
        return Scope.Documents(db.GeneratedDocumentSet, db, ctx)
            .Where(d => (d.Owner == me || (d.Owner == null && d.Deal != null && d.Deal.Owner == me)) && d.DocumentStatus == DocumentStatus.NEW
                && (d.FilledAt != null || (d.ErrorMessage != "" && !d.WaitingForInput))
                && (d.Deal == null || (d.Deal.DealStage != DealStage._7WON && d.Deal.DealStage != DealStage._9LOST && d.Deal.DealStage != DealStage._8MERGED && !d.Deal.Paused)));
    }

    public static string TemplateSubtitle(DocumentTemplate template)
    {
        if (template == null) return "";
        return Join(
            template.DocumentType?.Name,
            template.Product?.Name,
            template.ProductSection ? App.Translations.Documents.SectionOfOffer : "",
            template.Archived ? App.Translations.DokumentyUi.Archived : "");
    }

    public static string TypeSubtitle(AppDatabase db, IBusinessContext ctx, DocumentType type)
    {
        if (type == null) return "";
        var templates = Scope.DocumentTemplates(db.DocumentTemplateSet, db, ctx).Count(x => x.DocumentType == type);
        var documents = Scope.Documents(db.GeneratedDocumentSet, db, ctx).Count(x => x.DocumentType == type);
        return Join(
            App.Translations.DokumentyUi.DocumentType,
            Texts.Format(App.Translations.DokumentyUi.TemplatesCount, templates),
            Texts.Format(App.Translations.DokumentyUi.DocumentsCount, documents));
    }

    public static string AttachmentSubtitle(Attachment attachment)
    {
        if (attachment == null) return "";
        return Join(
            DealWithCompany(attachment.Deal),
            attachment.DocumentType?.Name,
            attachment.Activity?.Name);
    }
}

public static class ProductsUi
{

    public static string Subtitle(Product product)
    {
        if (product == null) return "";
        var currency = ProductSettings.CurrencyCode(product);
        return DocumentsUi.Join(
            product.ParentProduct == null ? "" : Texts.Format(App.Translations.DokumentyUi.SubproductOf, product.ParentProduct.Name),
            currency,
            product.Tenant?.Name,
            product.DeliveredIn == null || product.DeliveredIn != DeliveryApp.MAKEJ ? "" : Texts.Format(App.Translations.DokumentyUi.DeliveredIn, product.DeliveredIn.Name));
    }

    public static string TierSubtitle(PriceTier tier)
    {
        if (tier == null) return "";
        return DocumentsUi.Join(tier.Product?.Name, tier.Archived ? App.Translations.DokumentyUi.Archived : "");
    }

    public static string PriceItemSubtitle(PriceItem item)
    {
        if (item == null) return "";
        return DocumentsUi.Join(item.PriceTier?.Product?.Name, item.PriceTier?.Name, item.PriceItemType?.Name);
    }

    public static FieldAddon CurrencyAddon(PriceItem item)
    {
        var code = ProductSettings.CurrencyCode(item?.PriceTier?.Product);
        return string.IsNullOrWhiteSpace(code) ? FieldAddon.None : FieldAddon.OfString(code);
    }
}
