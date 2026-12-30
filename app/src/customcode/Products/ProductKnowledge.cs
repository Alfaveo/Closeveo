namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

public static class ProductKnowledge
{

    internal const int KnowledgeMinChars = 1500;
    internal const int KnowledgeMaxPerNote = 12_000;
    internal const int KnowledgeMaxTotal = 80_000;

    internal sealed class CatalogEntry
    {
        public string Id;

        public DefaultActivity Template;

        public DocumentTemplate Document;
        public string Kind;
        public string Line;

        public List<string> Aliases = new List<string>();

        public string Name => Document != null ? Document.Name : Template?.Name;
    }

    internal static string IdOf(DefaultActivity da) => ShortId(da.Id);

    internal static string IdOf(DocumentTemplate template) => ShortId(template.Id);

    internal static string ShortId(Guid id) => id.ToString("N").Substring(0, 8);

    internal static List<CatalogEntry> Catalog(AppDatabase db, Product product, Tenant tenant)
    {
        var templates = ProductFamilyUtils.GetNextActivityOptions(db, product, tenant).ToList();
        var knowledge = new HashSet<Guid>(KnowledgeNotes(db, product, tenant).Select(n => n.Id));
        var result = new List<CatalogEntry>();

        foreach (var da in templates)
        {
            try
            {
                if (da.Archived || da.ImplicitStep || knowledge.Contains(da.Id))
                    continue;
                if (da?.StepVisibility == StepVisibility.SYSTEM)
                    continue;
                if (da?.DefaultActivityState == ActivityState.SEND)
                    continue;

                var kind = KindOf(da);
                if (kind == null || kind == "document")
                    continue;
                if (!StepRunner.IsPlainActivity(da))
                    continue;

                result.Add(new CatalogEntry { Id = IdOf(da), Template = da, Kind = kind, Line = CatalogLine(da, kind) });
            }
            catch (Exception ex)
            {

                App.Log.Warning($"ProductKnowledge: template '{da?.Name}' skipped in the catalog ({ex.Message}).");
            }
        }

        result.AddRange(DocumentEntries(db, product, tenant));
        return result.OrderBy(e => e.Kind).ThenBy(e => e.Name).ToList();
    }

    internal static List<DocumentTemplate> DocumentTemplates(AppDatabase db, Product product, Tenant tenant)
    {
        var line = new HashSet<Guid>(ProductFamilyUtils.Lineage(product).Select(p => p.Id));
        return Scope.OfTenant(db, tenant, db.DocumentTemplateSet).Where(t => !t.Archived).ToList()
            .Where(t => t.Product == null || line.Contains(t.Product.Id))
            .OrderBy(t => t.Order).ThenBy(t => t.Name)
            .ToList();
    }

    private static List<CatalogEntry> DocumentEntries(AppDatabase db, Product product, Tenant tenant)
    {
        var result = new List<CatalogEntry>();
        var templates = DocumentTemplates(db, product, tenant);
        if (templates.Count == 0)
            return result;

        var steps = DocumentSteps(db, tenant).ToLookup(s => s.Template, s => s.Step);
        foreach (var t in templates.Where(t => !t.ProductSection))
        {
            try
            {
                var entry = new CatalogEntry { Id = IdOf(t), Document = t, Kind = "document", Line = DocumentLine(db, t) };
                foreach (var step in steps[t.Id])
                    entry.Aliases.AddRange(IdsOf(step));
                result.Add(entry);
            }
            catch (Exception ex)
            {
                App.Log.Warning($"ProductKnowledge: document template '{t?.Name}' skipped in the catalog ({ex.Message}).");
            }
        }
        return result;
    }

    private static List<(Guid Step, Guid Template)> DocumentSteps(AppDatabase db, Tenant tenant)
    {
        var result = new List<(Guid Step, Guid Template)>();
        foreach (var step in Scope.OfTenant(db, tenant, db.DefaultActivitySet)
            .Where(a => a.StepOperation == StepOperation.DOCUMENT_FILL && a.DocumentTemplate != null).ToList())
        {
            try
            {
                var template = step.DocumentTemplate;
                if (template != null)
                    result.Add((step.Id, template.Id));
            }
            catch (NullReferenceException)
            {

            }
        }
        return result;
    }

    private static IEnumerable<string> IdsOf(Guid id) => new[] { ShortId(id), id.ToString("N"), id.ToString() };

    internal static Func<string, string> DocumentIdMap(AppDatabase db, Tenant tenant) => DocumentIdMap(DocumentSteps(db, tenant));

    internal static Func<string, string> DocumentIdMap(IEnumerable<(Guid Step, Guid Template)> steps)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (step, template) in steps ?? Enumerable.Empty<(Guid, Guid)>())
        {
            var id = ShortId(template);
            foreach (var form in IdsOf(step))
                map[form] = id;
            map[template.ToString("N")] = id;
            map[template.ToString()] = id;
        }
        return key => key != null && map.TryGetValue(key.Trim(), out var id) ? id : key;
    }

    private static string KindOf(DefaultActivity da)
    {
        var type = da?.Type;
        if (type == ActivityType.Document) return "document";
        if (type == ActivityType.OutgoingEmail) return "email";
        if (type == ActivityType.PhoneCall) return "call";
        if (type == ActivityType.Meeting) return "meeting";
        if (type == ActivityType.Task) return "task";
        if (type == ActivityType.Note) return "note";
        return null;
    }

    internal static bool CarriesDocumentLink(DefaultActivity da)
    {
        var body = (da?.Description ?? "") + " " + (da?.EmailSubject ?? "");
        return body.Contains("{{document_link}}") || body.Contains("{{offer_link}}");
    }

    private static string CatalogLine(DefaultActivity da, string kind)
    {
        var sb = new StringBuilder();
        sb.Append(IdOf(da)).Append(" | ").Append(da.Name).Append(" | ").Append(kind);
        sb.Append(" | product: ").Append(da?.Product?.Name ?? "any");
        var assignee = da?.DefaultAssignmentTo?.Name;
        if (!string.IsNullOrWhiteSpace(assignee))
            sb.Append(" | assigned to ").Append(assignee);
        if (da.DaysOffset != 0)
            sb.Append(" | +").Append(da.DaysOffset.ToString(CultureInfo.InvariantCulture)).Append(" days");

        if (kind == "email")
        {
            var subject = (da.EmailSubject ?? "").Trim();
            if (subject.Length > 0)
                sb.Append(" | subject: ").Append(subject);
            if (CarriesDocumentLink(da))
                sb.Append(" | carries the link of the document it follows - create it AFTER a document");
        }

        var summary = Shorten(ActivityEvidence.PlainText(da.Description ?? ""), 160);
        if (summary.Length > 0)
            sb.Append(" | ").Append(summary);

        return sb.ToString();
    }

    private static string DocumentLine(AppDatabase db, DocumentTemplate template)
    {
        var sb = new StringBuilder();
        sb.Append(IdOf(template)).Append(" | ").Append(template.Name).Append(" | document");
        sb.Append(" | product: ").Append(template?.Product?.Name ?? "any");
        var owner = template?.DefaultOwner?.Name;
        if (!string.IsNullOrWhiteSpace(owner))
            sb.Append(" | assigned to ").Append(owner);
        var type = template?.DocumentType?.Name;
        if (!string.IsNullOrWhiteSpace(type))
            sb.Append(" | type ").Append(type);
        if (template.Signable)
            sb.Append(" | signable online");
        if (template.ProductSection)
            sb.Append(" | a section of an offer, taken in by the offer of the deal's main product, never a document of its own");
        sb.Append(DocumentFill.RunsModel(db, template)
            ? " | a draft written by AI from the deal; a note becomes its brief"
            : " | a draft from merge fields only, no AI");
        return sb.ToString();
    }

    internal static CatalogEntry Resolve(IReadOnlyList<CatalogEntry> catalog, string idOrName)
    {
        if (catalog == null || string.IsNullOrWhiteSpace(idOrName))
            return null;

        var key = idOrName.Trim();
        var byId = catalog.FirstOrDefault(e => string.Equals(e.Id, key, StringComparison.OrdinalIgnoreCase));
        if (byId != null)
            return byId;

        var isGuid = Guid.TryParse(key, out var guid);
        if (isGuid)
        {
            var byGuid = catalog.FirstOrDefault(e => e.Template?.Id == guid || e.Document?.Id == guid);
            if (byGuid != null)
                return byGuid;
        }

        var alias = isGuid ? guid.ToString("N") : key;
        var byAlias = catalog.FirstOrDefault(e => e.Aliases != null && e.Aliases.Any(a => string.Equals(a, alias, StringComparison.OrdinalIgnoreCase)));
        if (byAlias != null || isGuid)
            return byAlias;

        var byName = catalog.Where(e => string.Equals(e.Name?.Trim(), key, StringComparison.OrdinalIgnoreCase)).ToList();
        return byName.Count == 1 ? byName[0] : null;
    }

    internal static string CatalogSection(IReadOnlyList<CatalogEntry> catalog)
    {
        var sb = new StringBuilder("## Activity catalog\n\n");
        if (catalog == null || catalog.Count == 0)
            return sb.Append("No template is available for this deal - nothing can be created from a template.").ToString();

        sb.Append("Templates you may create from (create_activity uses the id in the first column). A row of the kind ");
        sb.Append("\"document\" is a document template: create_activity with its id creates that DOCUMENT on the deal, ");
        sb.Append("as a draft the sales rep confirms - it is not an activity and has no date.\n");
        sb.Append("id | name | kind | product | offset | details\n");
        foreach (var e in catalog)
            sb.Append(e.Line).Append('\n');
        return sb.ToString();
    }

    internal static List<DefaultActivity> KnowledgeNotes(AppDatabase db, Product product, Tenant tenant)
    {
        var named = new HashSet<Guid>(db.ActivityRulesSet.ToList()
            .SelectMany(r => r.NextActivities ?? Enumerable.Empty<DefaultActivity>())
            .Where(t => t != null)
            .Select(t => t.Id));

        return ProductFamilyUtils.GetNextActivityOptions(db, product, tenant).ToList()
            .Where(da => da.Type == ActivityType.Note
                && StepRunner.IsPlainActivity(da)
                && !da.ImplicitStep
                && !named.Contains(da.Id)
                && ActivityEvidence.PlainText(da.Description ?? "").Length >= KnowledgeMinChars)
            .OrderBy(da => da.Name)
            .ToList();
    }

    internal static string KnowledgeSection(AppDatabase db, Product product, Tenant tenant,
        int maxTotal = KnowledgeMaxTotal, int maxPerNote = KnowledgeMaxPerNote)
    {
        var notes = KnowledgeNotes(db, product, tenant)
            .Select(n => (Note: n, Text: ActivityEvidence.PlainText(n.Description ?? "")))
            .ToList();

        var sb = new StringBuilder("## Product knowledge (internal notes, not for the customer as written)\n\n");
        if (notes.Count == 0)
            return sb.Append("No internal knowledge notes exist for this product.").ToString();

        var kept = notes.Select(n => (n.Note, Text: Shorten(n.Text, maxPerNote))).ToList();
        var omitted = new List<string>();
        while (kept.Count > 0 && kept.Sum(k => k.Text.Length) > maxTotal)
        {
            var longest = kept.OrderByDescending(k => k.Text.Length).First();
            kept.Remove(longest);
            omitted.Add(longest.Note.Name);
        }

        foreach (var k in kept)
            sb.Append("### ").Append(k.Note.Name).Append("\n").Append(k.Text).Append("\n\n");
        if (omitted.Count > 0)
            sb.Append("(omitted for length: ").Append(string.Join(", ", omitted)).Append(")\n");
        return sb.ToString();
    }

    internal static string DocumentTemplatesSection(AppDatabase db, Product product, IReadOnlyList<CatalogEntry> catalog, Tenant tenant)
    {
        var sb = new StringBuilder("## Document templates\n\n");
        var templates = DocumentTemplates(db, product, tenant);
        if (templates.Count == 0)
            return sb.Append("No document template is available for this product.").ToString();

        sb.Append("A document is created directly from its template (create_activity with the catalog id), never by an activity.\n");
        foreach (var t in templates)
        {
            sb.Append("- ").Append(t.Name);
            var type = t?.DocumentType?.Name;
            if (!string.IsNullOrWhiteSpace(type))
                sb.Append(" | type ").Append(type);
            if (!string.IsNullOrWhiteSpace(t.NumberPrefix))
                sb.Append(" | number prefix ").Append(t.NumberPrefix);
            if (t.Signable)
                sb.Append(" | signable online");
            if (t.ProductSection)
                sb.Append(" | a section of an offer, never a document of its own");
            var entry = (catalog ?? Array.Empty<CatalogEntry>()).FirstOrDefault(e => e.Document?.Id == t.Id);
            sb.Append(entry != null ? " | catalog id " + entry.Id : " | not in the catalog of this deal");
            sb.Append('\n');
        }
        return sb.ToString();
    }

    internal static string OpenActivitiesSection(AppDatabase db, Deal deal)
    {
        var sb = new StringBuilder("## Open activities of this deal\n\n");
        if (deal == null)
            return sb.Append("No deal.").ToString();

        var open = db.ActivitySet
            .Where(a => a.Deal == deal && (a.ActivityState == ActivityState.NEW || a.ActivityState == ActivityState.AI))
            .ToList()
            .Where(a => a?.StepVisibility != StepVisibility.SYSTEM)
            .OrderBy(a => a.PlannedTo ?? a.DateCreated)
            .ToList();
        if (open.Count == 0)
            return sb.Append("Nothing is open.").ToString();

        sb.Append("id | name | type | planned | template\n");
        foreach (var a in open)
            sb.Append(a.Id).Append(" | ").Append(a.Name).Append(" | ").Append(a?.Type?.Code ?? "-")
              .Append(" | ").Append(a.PlannedTo.HasValue ? a.PlannedTo.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "no date")
              .Append(" | ").Append(a?.DefaultActivity == null ? "-" : IdOf(a.DefaultActivity)).Append('\n');
        return sb.ToString();
    }

    internal static string FollowUpsSection(AppDatabase db, Activity source)
    {
        var sb = new StringBuilder("## Follow-ups that already exist for this call\n\n");
        if (source == null)
            return sb.Append("None.").ToString();

        var children = db.ActivitySet
            .Where(a => a.PreviousActivity == source && a.ActivityState != ActivityState.CANCEL)
            .ToList()
            .Where(a => StepRunner.IsPlainActivity(a?.DefaultActivity))
            .OrderBy(a => a.DateCreated)
            .ToList();
        var documents = db.GeneratedDocumentSet
            .Where(d => d.SourceActivity == source && d.DocumentStatus != DocumentStatus.CANCELED)
            .ToList()
            .OrderBy(d => d.DateCreated)
            .ToList();
        if (children.Count == 0 && documents.Count == 0)
            return sb.Append("None - no rule created a follow-up.").ToString();

        if (children.Count > 0)
        {
            sb.Append("id | name | type | planned | state | template\n");
            foreach (var a in children)
                sb.Append(a.Id).Append(" | ").Append(a.Name).Append(" | ").Append(a?.Type?.Code ?? "-")
                  .Append(" | ").Append(a.PlannedTo.HasValue ? a.PlannedTo.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "no date")
                  .Append(" | ").Append(a?.ActivityState?.Code ?? "-")
                  .Append(" | ").Append(a?.DefaultActivity == null ? "-" : IdOf(a.DefaultActivity)).Append('\n');
        }

        if (documents.Count > 0)
        {
            if (children.Count > 0) sb.Append('\n');
            sb.Append("Documents created for this call (a document is not an activity; never create the same one again - ");
            sb.Append("an e-mail that sends one names its id in \"after\"):\n");
            sb.Append("id | name | number | status | catalog id of its template\n");
            foreach (var d in documents)
                sb.Append(d.Id).Append(" | ").Append(d?.DocumentTemplate?.Name ?? d.Name).Append(" | ").Append(d.DocumentNumber ?? "-")
                  .Append(" | ").Append(d?.DocumentStatus?.Code ?? "-")
                  .Append(" | ").Append(d?.DocumentTemplate == null ? "-" : IdOf(d.DocumentTemplate)).Append('\n');
        }
        return sb.ToString();
    }

    internal static string UsersSection(AppDatabase db)
    {
        var names = TenantMatch.Users(db).ToList()
            .Select(u => (u.Name ?? "").Trim())
            .Where(n => n.Length > 0)
            .Distinct()
            .OrderBy(n => n)
            .ToList();
        return "## Users (possible task assignees)\n\n" + (names.Count == 0 ? "None." : string.Join("\n", names));
    }

    internal static string IdOf(Product p) => p.Id.ToString("N").Substring(0, 8);

    internal static List<Product> Products(AppDatabase db, Tenant tenant)
    {
        var all = ProductFamilyUtils.ProductsOfTenant(db, tenant);
        var parents = new HashSet<Guid>(all.Where(p => p.ParentProduct != null).Select(p => p.ParentProduct.Id));
        return all.Where(p => !parents.Contains(p.Id)).OrderBy(p => p.Name).ToList();
    }

    internal static Product ResolveProduct(IReadOnlyList<Product> products, string idOrName)
    {
        if (products == null || string.IsNullOrWhiteSpace(idOrName))
            return null;

        var key = idOrName.Trim();
        var byId = products.FirstOrDefault(p => string.Equals(IdOf(p), key, StringComparison.OrdinalIgnoreCase));
        if (byId != null)
            return byId;
        if (Guid.TryParse(key, out var guid))
            return products.FirstOrDefault(p => p.Id == guid);

        var byName = products.Where(p => string.Equals(p.Name?.Trim(), key, StringComparison.OrdinalIgnoreCase)).ToList();
        return byName.Count == 1 ? byName[0] : null;
    }

    internal static string ProductsSection(AppDatabase db, Deal deal)
    {
        var sb = new StringBuilder("## Products and deals of this customer\n\n");
        if (deal == null)
            return sb.Append("No deal.").ToString();

        var product = deal.Product;
        var root = ProductFamilyUtils.Root(product);
        sb.Append("This deal: ").Append(deal.Name).Append(" (id ").Append(deal.Id).Append(") | product ")
          .Append(product?.Name ?? "-").Append(product == null ? "" : " (" + IdOf(product) + ")")
          .Append(" | family ").Append(root?.Name ?? "-")
          .Append(" | stage ").Append(deal?.DealStage?.Code ?? "-").Append("\n\n");

        var others = DealUtils.OpenDealsOfCustomer(db, deal);
        sb.Append("Other open deals of this customer - the deal for that product EXISTS; put an activity on it with \"deal\": \"<id>\", never create_deal:\n");
        if (others.Count == 0)
            sb.Append("None.\n");
        foreach (var d in others)
            sb.Append(d.Id).Append(" | ").Append(d.Name).Append(" | product ").Append(d?.Product?.Name ?? "-")
              .Append(d.Product == null ? "" : " (" + IdOf(d.Product) + ")")
              .Append(" | stage ").Append(d?.DealStage?.Code ?? "-").Append('\n');

        var taken = new HashSet<Guid>(others.Where(d => d.Product != null).Select(d => d.Product.Id));
        sb.Append("\nProducts a NEW deal may be created for (create_deal uses the id in the first column; one product = one deal):\n");
        sb.Append("id | name | family | note\n");
        foreach (var p in Products(db, deal?.Tenant))
        {
            string note;
            if (product != null && p.Id == product.Id) note = "this deal's product - never create_deal";
            else if (taken.Contains(p.Id)) note = "the customer has an open deal for it - use \"deal\"";
            else if (root != null && ProductFamilyUtils.Root(p)?.Id == root.Id) note = "same family as this deal";
            else note = "";
            sb.Append(IdOf(p)).Append(" | ").Append(p.Name).Append(" | ").Append(ProductFamilyUtils.Root(p)?.Name ?? "-")
              .Append(" | ").Append(note).Append('\n');
        }
        return sb.ToString();
    }

    internal static string Shorten(string text, int max)
    {
        var t = (text ?? "").Trim();
        if (t.Length <= max)
            return t;
        return t.Substring(0, Math.Max(0, max - 1)).TrimEnd() + "…";
    }
}
