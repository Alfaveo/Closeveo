namespace Closeveo;

using System;
using System.Linq;

public static class AttachmentPreview
{
    private static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".webp", ".gif" };

    public static bool IsImage(string fileName)
    {
        var ext = System.IO.Path.GetExtension(fileName ?? "").ToLowerInvariant();
        return ImageExtensions.Contains(ext);
    }

    public static Attachment LatestImage(AppDatabase db, IBusinessContext ctx, Deal deal, Activity activity)
    {
        if (deal == null && activity == null) return null;
        var set = Scope.VisibleAttachments(db.AttachmentSet, db, ctx);
        var candidates = deal != null
            ? set.Where(a => a.Deal == deal || (a.Activity != null && a.Activity.Deal == deal))
            : set.Where(a => a.Activity == activity);
        return candidates.OrderByDescending(a => a.DateCreated).Take(50).ToList()
            .FirstOrDefault(a => IsImage(a.Name) && a.File != null && a.File.HasAnyRevision());
    }

    public static string Url(Attachment attachment)
        => attachment?.File == null || !attachment.File.HasAnyRevision() ? "" : App.Urls.Documents.Generate(attachment.File.GetLatestRevision());

    public static string LatestImageUrl(AppDatabase db, IBusinessContext ctx, Deal deal, Activity activity)
        => Url(LatestImage(db, ctx, deal, activity));
}
