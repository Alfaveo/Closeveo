namespace Closeveo;

internal static class DealContextSections
{
    private static string Trim(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal static string DealSection(Deal deal, string heading = "## Deal")
    {
        var sb = new StringBuilder();
        sb.Append(heading).Append("\n\n");
        sb.Append($"Name: {deal.Name}\n");

        var number = Trim(deal.DealNumber);
        if (number != null)
            sb.Append($"Number: {number}\n");

        var stage = deal?.DealStage;
        if (stage != null)
            sb.Append($"Stage: {stage.Code} - {stage.Name}\n");

        sb.Append($"Value: {deal.Value:0.##}\n");
        sb.Append($"Probability: {deal.Probability:0.##} %\n");

        var closure = Trim(deal.ExpectedClosure);
        if (closure != null)
            sb.Append($"Expected closure: {closure}\n");

        sb.Append($"Created: {deal.DateCreated:yyyy-MM-dd}\n");

        var owner = deal?.Owner;
        if (owner != null)
            sb.Append($"Owner: {owner.Name}\n");

        var product = deal?.Product;
        if (product != null)
            sb.Append($"Product: {product.Name}\n");

        var tier = deal?.PriceTier;
        if (tier != null)
            sb.Append($"Price tier: {tier.Name}\n");

        var company = deal?.Company;
        if (company != null)
        {
            sb.Append($"\nCompany: {company.Name}\n");
            AppendIfSet(sb, "  Company ID (IČO)", company.ICO);
            AppendIfSet(sb, "  Industry", company.Industry);
            AppendIfSet(sb, "  Web", company.Web);
            AppendIfSet(sb, "  Address", company.Adress);
            AppendIfSet(sb, "  Profile", company.Profile);
        }

        var contacts = DealContacts.Of(deal);
        for (var i = 0; i < contacts.Count; i++)
        {
            var contact = contacts[i];
            sb.Append($"\n{(i == 0 && deal?.Contact != null ? "Contact (main)" : "Contact")}: {contact.Name} {contact.Surname}\n");
            AppendIfSet(sb, "  Role", contact.Role);
            AppendIfSet(sb, "  E-mail", contact.Email);
            AppendIfSet(sb, "  Phone", contact.Phone);
            AppendIfSet(sb, "  Profile", contact.Profile);
            AppendIfSet(sb, "  Note", contact.Note);
        }

        var source = deal?.CreatedFromDeal;
        if (source != null)
            sb.Append($"\nFollows up on deal: {source.Name}\n");

        var reason = Trim(deal.ReasonForLossOrWin);
        if (reason != null)
            sb.Append($"\nReason for win / loss:\n{reason}\n");

        var description = Trim(deal.Description);
        if (description != null)
            sb.Append($"\nDeal description (continuously maintained summary):\n{description}\n");

        return sb.ToString();
    }

    private static void AppendIfSet(StringBuilder sb, string label, string value)
    {
        var trimmed = Trim(value);
        if (trimmed != null)
            sb.Append($"{label}: {trimmed}\n");
    }

    internal static string DealItemsSection(AppDatabase db, Deal deal, string heading = "## Deal items")
    {
        var items = db.DealItemSet.Where(i => i.Deal == deal).ToArray();
        if (items.Length == 0)
            return heading + "\n\nNo items.";

        var sb = new StringBuilder(heading + "\n\n");
        foreach (var item in items)
        {
            sb.Append($"- {item.Name}: {item.Price:0.##}");
            if (item.Count != 0)
                sb.Append($" × {item.Count}");
            if (item.Recurring)
                sb.Append(" (recurring)");

            var tier = item?.PriceTier;
            if (tier != null)
                sb.Append($", tier {tier.Name}");

            var description = Trim(item.Description);
            if (description != null)
                sb.Append($"\n  {description}");

            sb.Append('\n');
        }

        return sb.ToString();
    }
}
