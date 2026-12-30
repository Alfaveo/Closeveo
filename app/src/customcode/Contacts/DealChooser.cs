namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;

internal static class DealChooser
{
    internal sealed class Message
    {

        public string Kind = "";
        public string Subject = "";
        public string Text = "";

        public Product Product;

        public AppUser Recipient;

        public string Origin = "DealChooser";
    }

    internal const string OutputContract =
        "OUTPUT FORMAT - return ONLY a JSON object, no other text, no code fences:\n"
        + "{\"deal\": 2, \"sure\": true, \"reason\": \"one short sentence\"}\n"
        + "deal is the number of the deal from the list. When the message does not tell which deal it is about, "
        + "return {\"deal\": 0, \"sure\": false, \"reason\": \"...\"}. Never guess: a wrong deal is worse than none.";

    private const int MaxTextLength = 4000;

    internal static bool IsLive(Deal deal) =>
        deal?.DealStage != null && deal.DealStage != DealStage._7WON && deal.DealStage != DealStage._9LOST && deal.DealStage != DealStage._8MERGED;

    internal static Deal Choose(AppDatabase db, IEnumerable<Deal> candidates, Deal fallback, Message message)
    {
        var live = (candidates ?? Enumerable.Empty<Deal>())
            .Where(d => d != null)
            .GroupBy(d => d.Id).Select(g => g.First())
            .Where(IsLive)
            .ToList();
        if (live.Count == 0) return fallback;
        if (live.Count == 1) return live[0];

        message ??= new Message();
        var ordered = ByRule(live);

        var productId = message.Product?.Id;
        if (productId != null)
        {
            var ofProduct = ordered.Where(d => d.Product?.Id == productId).ToList();
            if (ofProduct.Count == 1)
            {
                App.Log.Info($"{message.Origin}: {live.Count} live deals, '{ofProduct[0].Name}' is the only one of product "
                    + $"'{message.Product.Name}'.");
                return ofProduct[0];
            }
        }

        var asked = Ask(db, ordered, message);
        if (asked != null) return asked;

        var recipientId = message.Recipient?.Id;
        if (recipientId != null)
        {
            var own = ordered.Where(d => d.Owner?.Id == recipientId).ToList();
            if (own.Count == 1)
            {
                App.Log.Info($"{message.Origin}: {live.Count} live deals, '{own[0].Name}' is the only one of {message.Recipient.Name}.");
                return own[0];
            }
        }

        App.Log.Info($"{message.Origin}: {live.Count} live deals and nothing tells them apart - '{ordered[0].Name}' by the rule "
            + "(furthest stage, then newest).");
        return ordered[0];
    }

    private static List<Deal> ByRule(List<Deal> live) =>
        live.OrderByDescending(d => d.DealStage?.Probability ?? 0m).ThenByDescending(d => d.DateCreated).ToList();

    private static Deal Ask(AppDatabase db, List<Deal> deals, Message message)
    {
        if (string.IsNullOrWhiteSpace(message.Subject) && string.IsNullOrWhiteSpace(message.Text))
            return null;
        try
        {
            if (!AiGatewayClient.IsConfigured && AiService.RunOverride == null)
                return null;
            var setting = PromptLookup.Resolve(db, DefaultPromptFor.DEAL_CHOICE, null);
            if (setting == null || string.IsNullOrWhiteSpace(setting.Prompt))
            {
                App.Log.Info($"{message.Origin}: no prompt of the role DEAL_CHOICE - the deal is chosen by the rule.");
                return null;
            }

            var facts = deals.Select(d => Describe(db, d)).ToList();
            var input = BuildInput(facts, message);
            string raw;
            using (AiCostLedger.For(deal: deals[0], label: setting.Name))
                raw = ActivityAi.RunPrompt(db, setting, input, OutputContract, "choosing the deal of a message");

            var index = Parse(raw, deals.Count, out var reason);
            App.Log.Info($"{message.Origin}: {deals.Count} live deals, the model says "
                + (index > 0 ? $"'{deals[index - 1].Name}'" : "it cannot tell") + $" ({reason}).");
            return index > 0 ? deals[index - 1] : null;
        }
        catch (Exception ex)
        {
            App.Log.Warning($"{message.Origin}: choosing the deal by the model failed ({ex.Message}) - the rule decides.");
            return null;
        }
    }

    internal sealed class DealFacts
    {
        public string Name = "";
        public string Number = "";
        public string Product = "";
        public string Stage = "";
        public string Owner = "";
        public string Value = "";
        public string Created = "";
        public string Description = "";
        public List<string> LastActivities = new List<string>();
    }

    private static DealFacts Describe(AppDatabase db, Deal d)
    {
        var facts = new DealFacts
        {
            Name = d.Name ?? "",
            Number = d.DealNumber ?? "",
            Product = d.Product?.Name ?? "",
            Stage = d.DealStage?.Name ?? "",
            Owner = d.Owner?.Name ?? "",
            Value = d.Value > 0 ? d.Value.ToString("0", CultureInfo.InvariantCulture) : "",
            Created = d.DateCreated.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Description = ActivityUtils.Truncate((d.Description ?? "").Trim(), 600),
        };
        try
        {
            var last = db.ActivitySet
                .Where(a => a.Deal == d && a.ActivityState != ActivityState.CANCEL)
                .OrderByDescending(a => a.DateCreated).Take(4).ToList();
            foreach (var a in last)
                facts.LastActivities.Add($"{(a.PlannedTo ?? a.DateCreated).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} "
                    + $"{a.Type?.Name}: {ActivityUtils.Truncate((a.Name ?? "").Trim(), 120)}");
        }
        catch (Exception ex)
        {
            App.Log.Warning($"DealChooser: the activities of deal '{d.Name}' could not be read: {ex.Message}");
        }
        return facts;
    }

    internal static string BuildInput(IList<DealFacts> deals, Message message)
    {
        var sb = new StringBuilder();
        sb.Append("Today is ").Append(DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(".\n\n");
        sb.Append("MESSAGE (").Append(string.IsNullOrWhiteSpace(message.Kind) ? "inbound message" : message.Kind).Append(")\n");
        if (message.Recipient != null) sb.Append("Received by: ").Append(message.Recipient.Name).Append('\n');
        if (message.Product != null) sb.Append("Product of the channel: ").Append(message.Product.Name).Append('\n');
        if (!string.IsNullOrWhiteSpace(message.Subject)) sb.Append("Subject: ").Append(message.Subject.Trim()).Append('\n');
        if (!string.IsNullOrWhiteSpace(message.Text))
            sb.Append("Text:\n").Append(ActivityUtils.Truncate(message.Text.Trim(), MaxTextLength)).Append('\n');

        sb.Append("\nLIVE DEALS OF THE CUSTOMER\n");
        for (var i = 0; i < deals.Count; i++)
        {
            var d = deals[i];
            sb.Append(i + 1).Append(". ").Append(d.Name);
            if (d.Number.Length > 0) sb.Append(" (").Append(d.Number).Append(')');
            sb.Append('\n');
            if (d.Product.Length > 0) sb.Append("   Product: ").Append(d.Product).Append('\n');
            if (d.Stage.Length > 0) sb.Append("   Stage: ").Append(d.Stage).Append('\n');
            if (d.Owner.Length > 0) sb.Append("   Owner: ").Append(d.Owner).Append('\n');
            if (d.Value.Length > 0) sb.Append("   Value: ").Append(d.Value).Append('\n');
            sb.Append("   Created: ").Append(d.Created).Append('\n');
            if (d.Description.Length > 0) sb.Append("   Description: ").Append(d.Description).Append('\n');
            foreach (var a in d.LastActivities) sb.Append("   - ").Append(a).Append('\n');
        }
        return sb.ToString();
    }

    internal static int Parse(string raw, int count, out string reason)
    {
        reason = "unreadable answer";
        var text = raw ?? "";
        var from = text.IndexOf('{');
        var to = text.LastIndexOf('}');
        if (from < 0 || to <= from) return 0;
        try
        {
            using var doc = JsonDocument.Parse(text.Substring(from, to - from + 1));
            var root = doc.RootElement;
            if (root.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String)
                reason = ActivityUtils.Truncate(r.GetString() ?? "", 200);
            var sure = root.TryGetProperty("sure", out var s) && s.ValueKind == JsonValueKind.True;
            var index = 0;
            if (root.TryGetProperty("deal", out var d))
            {
                if (d.ValueKind == JsonValueKind.Number) d.TryGetInt32(out index);
                else if (d.ValueKind == JsonValueKind.String) int.TryParse(d.GetString(), out index);
            }
            if (!sure || index < 1 || index > count) return 0;
            return index;
        }
        catch (JsonException)
        {
            return 0;
        }
    }
}
