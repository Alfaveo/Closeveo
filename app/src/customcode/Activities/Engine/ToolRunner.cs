namespace Closeveo;

 using System;

public static class ToolRunner
{

    public static byte[] HtmlToPdf(string html)
    {
        var pdf = App.Tools.Pdf;
        if (pdf == null)
            throw new BusinessException(
                "ToolRunner: App.Tools.Pdf is not initialized. Tools are populated by the platform at "
                + "node application startup, so a PDF cannot be produced outside a running application.");

        return pdf.GenerateFromHtml(html ?? "", margins: PdfTool.Margins.None);
    }
}
