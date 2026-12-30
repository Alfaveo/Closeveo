namespace Closeveo;

public static class DocumentTypeLabels
{
    public static string Of(string name) => name switch
    {
        "Offer" => App.Translations.Documents.TypeOffer,
        "Contract" => App.Translations.Documents.TypeContract,
        "One-pager" => App.Translations.Documents.TypeOnePager,
        "Workbook" => App.Translations.Documents.TypeWorkbook,
        _ => name ?? "",
    };
}
