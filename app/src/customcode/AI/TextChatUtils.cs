namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Text;

public static class TextChatUtils
{

    private const int MaxInputChars = 300_000;

    public static bool IsFromAssistant(TextChat message)
    {
        if (message == null)
            return false;

        var author = message?.UserCreated;
        if (author == null)
            return false;

        var system = SystemUser();
        return system != null && author.Id == system.Id;
    }

    private static BusinessUser SystemUser()
    {
        try
        {
            return App.Security.TechnicalUsers.System;
        }
        catch (Exception ex)
        {
            App.Log.Warning($"TextChatUtils: failed to load the system user — {ex.Message}");
            return null;
        }
    }

    private static void ResolveTarget(AppDatabase db, Activity givenActivity, GeneratedDocument givenDocument,
        out Activity activity, out GeneratedDocument document)
    {
        activity = givenActivity;
        document = givenDocument;

        if (document == null && activity != null && activity.Type == ActivityType.Document)
            document = StepRunner.FindExistingDocument(db, activity);

        if (activity == null && document != null)
        {
            Activity owner = null;
            owner = document.Activity;
            activity = owner;
        }
    }

    internal static string LockReason(Activity activity, GeneratedDocument document, bool forUser = false)
    {
        if (document != null)
        {
            if (DocumentFill.IsRunning(document))
                return forUser ? App.Translations.TextChat.LockAiGenerating : "the AI is writing this document right now - ask again when it is done";
            if (!StepRunner.IsDocumentLocked(document))
                return null;
            if (document.DocumentStatus == DocumentStatus.CONFIRMED && !document.SignatureDate.HasValue)
                return forUser ? App.Translations.Documents.BodyLocked
                    : "the document is confirmed for the customer - the rep has to take it back to a draft first";
            if (!forUser)
                return $"the document is {StepRunner.DescribeLock(document)} - a change belongs in a new document";
            var signed = document.SignatureDate.HasValue || document.DocumentStatus == DocumentStatus.SIGNED;
            return Texts.Format(App.Translations.TextChat.LockDocument,
                signed ? App.Translations.TextChat.LockSigned : App.Translations.TextChat.LockSent);
        }

        if (activity == null)
            return forUser ? App.Translations.TextChat.LockNoText : "there is no text to work on";

        if (ActivityUtils.IsAiRunning(activity))
            return forUser ? App.Translations.TextChat.LockAiGenerating
                : "the AI is generating this text right now - ask again when it is done";

        if (activity.ActivityState == ActivityState.AI)
            return forUser ? App.Translations.TextChat.LockAiPreparing
                : "the AI is still preparing this activity - ask again when it is ready, or use Take over";

        if (activity.ActivityState != ActivityState.NEW)
            return forUser
                ? Texts.Format(App.Translations.TextChat.LockActivityClosed, activity.ActivityState?.Name ?? activity.ActivityState?.Code ?? "")
                : $"the activity is already {activity.ActivityState?.Name ?? activity.ActivityState?.Code ?? "closed"}"
                    + " - a change belongs in a new activity";

        return null;
    }

    private static string TextOf(Activity activity, GeneratedDocument document)
        => document != null ? document.Body ?? "" : activity?.Description ?? "";

    private static void WriteText(AppDatabase db, Activity activity, GeneratedDocument document, string text)
    {
        if (document != null)
        {
            document.Body = text;
            if (!document.FilledAt.HasValue) document.FilledAt = DateTime.Now;
        }
        else
        {
            activity.Description = text;
            ActivityEvidence.SetDescriptionBaseline(activity, text);
        }
        db.SaveChangesWithoutEventPropagation();
    }

    public static void Answer(AppDatabase db, TextChat message)
    {
        if (message == null)
            return;

        Activity givenActivity = null;
        givenActivity = message.Activity;
        GeneratedDocument givenDocument = null;
        givenDocument = message.Document;
        ResolveTarget(db, givenActivity, givenDocument, out var activity, out var document);

        if (activity == null && document == null)
        {
            App.Log.Warning("TextChatUtils.Answer: the message has neither an activity nor a document, nothing to answer from.");
            return;
        }

        if ((message.Activity == null && activity != null) || (message.Document == null && document != null))
        {
            if (message.Activity == null) message.Activity = activity;
            if (message.Document == null) message.Document = document;
            db.SaveChangesWithoutEventPropagation();
        }

        if (string.IsNullOrWhiteSpace(message.Text))
            return;

        var what = document != null ? $"document '{document.DocumentNumber}'" : $"activity '{activity?.Name}'";
        string answer;
        string snapshot = null;
        try
        {
            answer = Run(db, message, activity, document, out snapshot);
        }
        catch (Exception ex)
        {

            App.Log.Error($"TextChatUtils.Answer failed for {what}", ex);
            answer = "*" + Texts.Format(App.Translations.Chat.AnswerFailed, ex.Message) + "*";
            snapshot = null;
        }

        Reply(db, activity, document, answer, snapshot);
    }

    private static string Run(AppDatabase db, TextChat message, Activity activity, GeneratedDocument document,
        out string snapshot)
    {
        snapshot = null;
        var isDocument = document != null;
        Deal deal = null;
        deal = isDocument ? (document.Deal ?? activity?.Deal) : activity?.Deal;

        Product product = null;
        product = isDocument ? (document.Product ?? deal?.Product) : ProductFamilyUtils.SelectedProduct(activity);

        var purpose = isDocument ? "the document chat" : "the activity chat";
        var setting = PromptLookup.Require(db, isDocument ? DefaultPromptFor.DOCUMENT_CHAT : DefaultPromptFor.ACTIVITY_CHAT,
            product, purpose);

        var lockReason = LockReason(activity, document);
        var before = TextOf(activity, document);

        var protectedText = WidgetGuard.Protect(before, out var widgets);
        PriceBag prices = null;
        if (isDocument)
            protectedText = PriceGuard.Protect(protectedText, out prices);

        var input = BuildInput(db, message, activity, document, deal, protectedText, prices, lockReason);

        string raw;
        if (activity != null)
            raw = ActivityAi.RunAiTracked(db, activity,
                () => ActivityAi.RunPrompt(db, setting, input, TextChatProtocol.Instructions, purpose));
        else
            using (AiCostLedger.For(deal: document?.Deal, label: setting.Name))
                raw = ActivityAi.RunPrompt(db, setting, input, TextChatProtocol.Instructions, purpose);

        var reply = TextChatProtocol.Parse(raw);
        var text = string.IsNullOrWhiteSpace(reply.Message) ? "" : reply.Message.Trim();

        string note = null;
        if (reply.Truncated)
            note = App.Translations.TextChat.CutOffEdit;
        else if (reply.HasEdit && lockReason != null)
            note = Texts.Format(App.Translations.TextChat.NothingChanged, LockReason(activity, document, forUser: true));
        else if (reply.HasEdit)
        {
            var edited = Apply(protectedText, reply, widgets, prices, before, isDocument, out note);

            var now = document == null ? null : db.GeneratedDocumentSet.FirstOrDefault(d => d.Id == document.Id);
            var late = document == null ? null : LockReason(activity, now, forUser: true) ?? ((now?.Body ?? "") != before ? App.Translations.Documents.ChangedMeanwhile : null);
            if (edited != null && edited != before && late != null)
                note = Texts.Format(App.Translations.TextChat.NothingChanged, late);
            else if (edited != null && edited != before)
            {
                WriteText(db, activity, document, edited);
                snapshot = before;
                App.Log.Info($"TextChatUtils: {(isDocument ? $"document '{document.DocumentNumber}'" : $"activity '{activity.Name}'")} "
                    + $"changed by the chat ({before.Length} -> {edited.Length} chars); the previous version is kept for Undo.");
            }
        }

        if (text.Length == 0)
            text = "*" + (snapshot != null ? App.Translations.TextChat.TextChanged : App.Translations.Chat.NoAnswer) + "*";
        if (note != null)
            text += "\n\n*" + note + "*";
        return text;
    }

    private static string Apply(string protectedText, TextChatReply reply, WidgetGuard.WidgetBag widgets,
        PriceBag prices, string before, bool isDocument, out string note)
    {
        note = null;
        string edited;
        if (!string.IsNullOrEmpty(reply.FullBody))
            edited = HtmlUtils.NormalizeAiHtml(reply.FullBody);
        else
        {
            edited = AiService.ApplyEditBlocks(protectedText, reply.EditBlocksRaw, out var unresolved);

            if (unresolved > 0)
            {
                note = Texts.Format(App.Translations.TextChat.EditsNotPlaced, unresolved);
                return null;
            }
        }

        if (prices != null)
        {
            edited = PriceGuard.Restore(edited, prices, out var priceReport);
            if (!priceReport.Ok)
            {
                note = App.Translations.TextChat.PriceBlock;
                return null;
            }
        }

        edited = WidgetGuard.Restore(edited, widgets, out var widgetReport);
        if (!widgetReport.Ok)
        {
            note = Texts.Format(App.Translations.TextChat.Widgets, widgetReport);
            return null;
        }

        if (isDocument && !DocumentFlow.IsUsableDocumentBody(edited, before, out var reason))
        {
            note = Texts.Format(App.Translations.TextChat.Unusable, reason);
            return null;
        }

        return edited;
    }

    private static string BuildInput(AppDatabase db, TextChat current, Activity activity, GeneratedDocument document,
        Deal deal, string protectedText, PriceBag prices, string lockReason)
    {
        var sb = new StringBuilder();
        sb.Append(document != null ? CrmNames.ContextBlock(db, CrmNames.Of(document)) : CrmNames.ContextBlock(db, activity));

        sb.Append(document != null
            ? $"The text is the body of the customer document '{document.DocumentNumber}' ({document.Name}).\n"
            : $"The text is the call script / description of the activity '{activity?.Name}'.\n");
        if (lockReason != null)
            sb.Append($"The text is LOCKED: {lockReason}. Answer in the message only.\n");

        sb.Append("\nCurrent text (HTML):\n").Append(protectedText).Append("\n\n");
        if (prices != null)
            sb.Append(PriceGuard.Describe(prices));

        if (deal != null)
        {
            sb.Append(DealContextSections.DealSection(deal)).Append("\n\n");
            sb.Append(DealContextSections.DealItemsSection(db, deal)).Append("\n\n");
        }

        var transcripts = new List<(string Label, string Text)>();

        if (document == null && activity != null)
        {
            var ownSummary = ActivityEvidence.SummaryOf(db, activity);
            var ownAssessment = ActivityEvidence.AssessmentOf(db, activity);
            var ownTranscript = ActivityEvidence.CallEvidence(db, activity);
            if (ownSummary != null || ownAssessment != null || ownTranscript != null)
            {
                sb.Append($"## This activity ({activity.Type?.Name}, {activity.ActivityState?.Name})\n\n");
                if (ownSummary != null) sb.Append("Summary:\n").Append(ownSummary).Append("\n\n");
                if (ownAssessment != null) sb.Append("Assessment:\n").Append(ownAssessment).Append("\n\n");
            }
            if (ownTranscript != null)
                transcripts.Add(("Transcript of this activity", ownTranscript));
        }

        string transcript = null;
        if (document != null)
        {
            var da = activity?.DefaultActivity;
            var brief = !string.IsNullOrWhiteSpace(document.Brief) ? document.Brief
                : activity == null || da == null ? null : StepRunner.BriefOf(activity, da);
            if (!string.IsNullOrWhiteSpace(brief))
                sb.Append("## The brief the document was written from\n\n").Append(brief).Append("\n\n");
        }
        else if (activity != null)
        {
            Activity source = null;
            source = activity.PreviousActivity;
            if (source != null && !ActivityUtils.IsCancelled(source))
            {
                sb.Append($"## The previous activity: {source.Name}\n\n");
                var summary = ActivityEvidence.SummaryOf(db, source);
                if (!string.IsNullOrWhiteSpace(summary)) sb.Append("Summary:\n").Append(summary).Append("\n\n");
                var assessment = ActivityEvidence.AssessmentOf(db, source);
                if (!string.IsNullOrWhiteSpace(assessment)) sb.Append("Assessment:\n").Append(assessment).Append("\n\n");
                transcript = ActivityEvidence.CallEvidence(db, source);
            }

            var latest = deal == null ? null : ScriptPersonalization.LatestUsableDocument(db, deal, "TextChatUtils");
            if (latest != null)
                sb.Append($"## The deal's latest document {latest.DocumentNumber} (plain text)\n\n")
                  .Append(Shorten(ActivityEvidence.PlainText(latest.Body), 20_000)).Append("\n\n");
        }

        var tail = new StringBuilder();
        var thread = Thread(db, activity, document);
        var earlier = thread.FindAll(m => m.Id != current.Id);
        if (earlier.Count > 0)
        {
            tail.Append("## The conversation so far\n\n");
            foreach (var m in earlier)
                tail.Append(IsFromAssistant(m) ? "Assistant: " : "Rep: ").Append(m.Text).Append("\n\n");
        }
        tail.Append("## The rep's message\n\n").Append(current.Text);

        if (!string.IsNullOrWhiteSpace(transcript))
            transcripts.Add(("Transcript of the previous activity", transcript));

        foreach (var (label, text) in transcripts)
        {
            if (sb.Length + tail.Length + text.Length + 40 <= MaxInputChars)
                sb.Append(label).Append(":\n").Append(text).Append("\n\n");
            else
                sb.Append(label).Append(": (omitted — the context would overflow; the summary above stands in for it)\n\n");
        }

        return sb.Append(tail).ToString();
    }

    private static string Shorten(string text, int max)
        => string.IsNullOrEmpty(text) || text.Length <= max ? text ?? "" : text.Substring(0, max) + " …";

    private static void Reply(AppDatabase db, Activity activity, GeneratedDocument document, string text, string snapshot)
    {

        var reply = db.TextChatSet.Add(new TextChat { Text = text, Snapshot = snapshot ?? "", Activity = activity, Document = document });

        var system = SystemUser();
        if (system != null)
            reply.UserCreated = system;

        db.SaveChangesWithoutEventPropagation();
    }

    internal static List<TextChat> Thread(AppDatabase db, Activity activity, GeneratedDocument document)
    {
        var rows = new List<TextChat>();
        if (activity != null)
            rows.AddRange(db.TextChatSet.Where(m => m.Activity == activity).ToList());
        if (document != null)
            rows.AddRange(db.TextChatSet.Where(m => m.Document == document).ToList());

        var seen = new HashSet<Guid>();
        var result = new List<TextChat>();
        foreach (var m in rows.OrderBy(m => m.DateCreated))
            if (seen.Add(m.Id))
                result.Add(m);
        return result;
    }

    public sealed class UndoResult
    {
        public bool Success;
        public string Message = "";
    }

    private static TextChat LastEdit(AppDatabase db, Activity activity, GeneratedDocument document)
    {
        TextChat last = null;
        foreach (var m in Thread(db, activity, document))
            if (!string.IsNullOrEmpty(m.Snapshot) && IsFromAssistant(m))
                last = m;
        return last;
    }

    public static bool CanUndo(AppDatabase db, Activity activity)
    {
        if (activity == null)
            return false;
        ResolveTarget(db, activity, null, out var a, out var d);
        return LastEdit(db, a, d) != null;
    }

    public static bool CanUndo(AppDatabase db, GeneratedDocument document)
    {
        if (document == null)
            return false;
        ResolveTarget(db, null, document, out var a, out var d);
        return LastEdit(db, a, d) != null;
    }

    public static UndoResult UndoLastEdit(AppDatabase db, Activity activity)
    {
        ResolveTarget(db, activity, null, out var a, out var d);
        return Undo(db, a, d);
    }

    public static UndoResult UndoLastEdit(AppDatabase db, GeneratedDocument document)
    {
        ResolveTarget(db, null, document, out var a, out var d);
        return Undo(db, a, d);
    }

    private static UndoResult Undo(AppDatabase db, Activity activity, GeneratedDocument document)
    {
        if (activity == null && document == null)
            return new UndoResult { Message = App.Translations.TextChat.NothingToRestore };

        var last = LastEdit(db, activity, document);
        if (last == null)
            return new UndoResult { Message = App.Translations.TextChat.NoAiEdit };

        var lockReason = LockReason(activity, document, forUser: true);
        if (lockReason != null)
            return new UndoResult { Message = Texts.Format(App.Translations.TextChat.NothingUndone, lockReason) };

        var current = TextOf(activity, document);
        WriteText(db, activity, document, last.Snapshot);
        last.Snapshot = "";
        db.SaveChangesWithoutEventPropagation();

        Reply(db, activity, document, "*" + App.Translations.TextChat.RestoredNote + "*", current);
        App.Log.Info($"TextChatUtils: undo on {(document != null ? $"document '{document.DocumentNumber}'" : $"activity '{activity.Name}'")}.");
        return new UndoResult { Success = true, Message = App.Translations.TextChat.Restored };
    }
}
