namespace Closeveo;

using System;
using System.Text.RegularExpressions;

internal static class TextChatProtocol
{
    public const string MessageMarker = "@@@MESSAGE";
    public const string EndMarker = "@@@END";

    internal const string Instructions =
@"OUTPUT FORMAT - STRICT. Follow this exactly.

Your answer has two parts, in this order.

PART 1 - ALWAYS. A message for the sales rep:

@@@MESSAGE
<Markdown for the sales rep, in the language of the rep's message: the answer to the question, or a
short report of what you changed and what you deliberately left as it was>
@@@END

PART 2 - EXACTLY ONE of these three:
(a) Nothing. The text stays exactly as it is. Use this for a question, or when nothing needs to change.
(b) One or more edit blocks in the format described under EDIT BLOCKS below. Use this for local
    changes: a word, a sentence, a paragraph, one section.
(c) One full replacement block. Use this ONLY for a translation or a rewrite of most of the text:

@@@DOCUMENT
<the whole new text: the complete body HTML, from its first element to its last>
@@@END

Never combine (b) and (c). Every marker line (@@@MESSAGE, @@@EDIT, @@@FIND, @@@WITH, @@@DOCUMENT,
@@@END) stands alone on its own line, starting at the beginning of the line. Write nothing outside
these blocks: no preamble, no closing remark, no code fences around the answer.

QUESTION OR INSTRUCTION
Decide first which one the rep's last message is.
- A question (what, why, did the customer say, is there, what would you suggest) - answer it in the
  message and leave the text alone: option (a).
- An instruction (translate, shorten, rewrite, add, remove, fix, replace) - change ONLY what was asked.
  Everything else stays word for word, even the parts you would phrase differently. Report the change
  in the message in a sentence or two.
- When you cannot tell, treat it as a question and ask back in the message: an unwanted edit costs the
  rep more than one more turn.

LOCKED TEXT
When the input says the text is LOCKED, answer in the message only. Never output an edit block or a
@@@DOCUMENT block, not even when the rep explicitly asks for a change.

PROTECTED MARKERS - reproduce, never rewrite.
The text may contain markers of the form [[JVPRICE_1]] and [[JVWIDGET_1]] (numbered 1, 2, 3 and so on).
Each one stands for a block that is re-attached in code after your answer: [[JVPRICE_n]] is the price
block rendered from the deal's confirmed commercial items, [[JVWIDGET_n]] is an interactive calculator.
You do not see their contents and you must not change them. Copy every marker exactly as written,
exactly once, in the same place: in the @@@DOCUMENT body, and in every WITH body whose FIND contains
it. Never translate, renumber, wrap, add, move or delete a marker. A translation translates the text
around the markers, never the markers themselves.

EDIT BLOCKS - option (b)
The edit-block format and its rules follow. Inside this chat contract its closing ""Output rules"" are
replaced by the format above: the @@@MESSAGE block always comes first, then the edit blocks.

" + AiService.EditProtocolInstructions + @"

FULL REPLACEMENT - option (c)
The following rules apply to the body inside the @@@DOCUMENT block. Where they say ""return ONLY the
body HTML"", read: inside the @@@DOCUMENT block. The @@@MESSAGE block still comes first.

" + ScriptPersonalization.PersonalizeOutputContract;

    private static readonly Regex MessageLine = new Regex(
        @"^[ \t]*@@@MESSAGE[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex DocumentLine = new Regex(
        @"^[ \t]*@@@DOCUMENT[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex EndLine = new Regex(
        @"^[ \t]*@@@END[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex EditLine = new Regex(
        @"^[ \t]*@@@EDIT\b[^\n]*$", RegexOptions.Multiline | RegexOptions.Compiled);

    internal static TextChatReply Parse(string raw)
    {
        try
        {
            return ParseCore(raw);
        }
        catch (Exception)
        {

            return new TextChatReply { Message = (raw ?? string.Empty).Trim() };
        }
    }

    private static TextChatReply ParseCore(string raw)
    {
        var reply = new TextChatReply { Message = string.Empty };

        var text = HtmlUtils.StripCodeFences(raw);
        if (string.IsNullOrWhiteSpace(text))
            return reply;

        var message = MessageLine.Match(text);
        if (!message.Success)
        {

            reply.Message = text.Trim();
            return reply;
        }

        int bodyStart = message.Index + message.Length;
        int bodyEnd = text.Length;
        int restStart = text.Length;

        var end = EndLine.Match(text, bodyStart);
        var edit = EditLine.Match(text, bodyStart);
        var document = DocumentLine.Match(text, bodyStart);

        int changeAt = Math.Min(
            edit.Success ? edit.Index : int.MaxValue,
            document.Success ? document.Index : int.MaxValue);

        if (end.Success && end.Index < changeAt)
        {
            bodyEnd = end.Index;
            restStart = end.Index + end.Length;
        }
        else if (changeAt != int.MaxValue)
        {
            bodyEnd = changeAt;
            restStart = changeAt;
        }

        reply.Message = text.Substring(bodyStart, bodyEnd - bodyStart).Trim();

        var rest = text.Substring(restStart);
        if (string.IsNullOrWhiteSpace(rest))
            return reply;

        var fullStart = DocumentLine.Match(rest);
        if (fullStart.Success)
        {
            int from = fullStart.Index + fullStart.Length;
            var fullEnd = EndLine.Match(rest, from);
            if (!fullEnd.Success)
            {
                reply.Truncated = true;
                return reply;
            }

            var body = rest.Substring(from, fullEnd.Index - from).Trim();

            reply.FullBody = body.Length == 0 ? null : body;
            return reply;
        }

        var firstEdit = EditLine.Match(rest);
        if (firstEdit.Success)
        {
            var blocks = rest.Substring(firstEdit.Index);

            var lastEdit = LastMatch(EditLine, blocks);
            if (lastEdit == null || !EndLine.Match(blocks, lastEdit.Index + lastEdit.Length).Success)
            {
                reply.Truncated = true;
                return reply;
            }

            reply.EditBlocksRaw = blocks.Trim();
        }

        return reply;
    }

    private static Match LastMatch(Regex regex, string text)
    {
        Match last = null;
        for (var m = regex.Match(text); m.Success; m = m.NextMatch())
            last = m;
        return last;
    }
}

internal sealed class TextChatReply
{

    public string Message { get; set; }

    public string EditBlocksRaw { get; set; }

    public string FullBody { get; set; }

    internal bool Truncated { get; set; }

    public bool HasEdit => !string.IsNullOrEmpty(EditBlocksRaw) || !string.IsNullOrEmpty(FullBody);
}
