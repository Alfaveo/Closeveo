namespace Closeveo;

public static class DealChainHtmlUtils
{

    private const string Accent = "#e9a23b";

    private static readonly Dictionary<string, string> KeyColors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["NEXT"] = "#4ade80",
        ["STAY"] = "#b07bff",
        ["NORESPONSE"] = "#f0c977",
        ["CLOSE"] = "#a8e0c3",
        ["WON"] = "#e9a23b",
        ["LOST"] = "#e0705f",
        ["CANCEL"] = "#7a868b",
        ["SEND"] = "#5aa0ff",
        ["NEW"] = "#93a1b3",
        ["AI"] = "#c9d3df",
        ["STEP"] = "#5f6d7e",
        ["STEPDONE"] = "#38d0c6",
        ["STEPFAIL"] = "#ff6b6b",
        ["IMPLICIT"] = "#7cc4f0",
        ["MANUAL"] = "#c3a8ff",
        ["BOOKING"] = "#67e0b0",
        ["OTHER"] = "#7d8aa0",
    };

    private static readonly Dictionary<string, string> KeyDashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["STAY"] = "6 5",
        ["NORESPONSE"] = "2 4",
        ["CANCEL"] = "1 4",
        ["AI"] = "3 3",
        ["STEP"] = "4 4",
        ["IMPLICIT"] = "5 4",
        ["MANUAL"] = "2 3",
        ["OTHER"] = "3 3",
    };

    private static readonly Dictionary<string, System.Func<string>> KeyLabels = new Dictionary<string, System.Func<string>>(StringComparer.OrdinalIgnoreCase)
    {
        ["STEP"] = () => App.Translations.Chain.EngineStep,
        ["STEPDONE"] = () => App.Translations.Chain.KeyStepDone,
        ["STEPFAIL"] = () => App.Translations.Chain.KeyStepFailed,
        ["IMPLICIT"] = () => App.Translations.Chain.KeyAutomatic,
        ["MANUAL"] = () => App.Translations.Chain.BadgeManual,
        ["BOOKING"] = () => App.Translations.Chain.KeyBooking,
        ["OTHER"] = () => App.Translations.Chain.KeyUnknown,
    };

    private static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;

    private static string E(string s) => Html.E(s);
    private static string N(double v) => v.ToString("0.##", Inv);

    private static string LabelOfKey(string key)
        => KeyLabels.TryGetValue(key ?? "", out var l) ? l() : DealChainUtils.StateLabelOf(key);

    private static string Plural(int n, string one, string few, string many)
        => n == 1 ? one : (n >= 2 && n <= 4 ? few : many);

    public static string Render(DealChainUtils.ChainModel m)
    {
        if (m == null)
            return "";

        var sb = new StringBuilder();
        sb.Append("<section class=\"deal-chain\">");
        sb.Append("<style>").Append(Css(m)).Append("</style>");

        sb.Append("<div class=\"dc-head\"><div><p class=\"dc-eyebrow\">").Append(E(App.Translations.Chain.Eyebrow)).Append("</p>")
          .Append("<h1>").Append(E(m.DealName)).Append("</h1>")
          .Append("<p class=\"dc-sub\">").Append(E(App.Translations.Chain.Sub)).Append("</p></div>");
        sb.Append("<div class=\"dc-metrics\">")
          .Append(Metric(m.BusinessCount, Plural(m.BusinessCount, App.Translations.Chain.ActivityOne, App.Translations.Chain.ActivityFew, App.Translations.Chain.ActivityMany)))
          .Append(Metric(m.StepCount, Plural(m.StepCount, App.Translations.Chain.StepOne, App.Translations.Chain.StepFew, App.Translations.Chain.StepMany)))
          .Append(Metric(m.SystemCount, App.Translations.Chain.MetricSystem))
          .Append(Metric(m.LaneCount, Plural(m.LaneCount, App.Translations.Chain.BranchOne, App.Translations.Chain.BranchFew, App.Translations.Chain.BranchMany)))
          .Append(Metric(m.CancelledCount, App.Translations.Chain.MetricCancelled))
          .Append("</div></div>");

        if (m.Nodes.Count == 0)
        {
            var why = string.IsNullOrWhiteSpace(m.EmptyMessage)
                ? App.Translations.Deals.ChainNoActivities
                : m.EmptyMessage;
            sb.Append("<div class=\"dc-note\">").Append(E(why)).Append("</div></section>");
            return sb.ToString();
        }

        if (m.Warnings.Count > 0)
        {
            sb.Append("<div class=\"dc-warn\"><b>").Append(E(App.Translations.Chain.Warning)).Append("</b><ul>");
            foreach (var w in m.Warnings) sb.Append("<li>").Append(E(w)).Append("</li>");
            sb.Append("</ul></div>");
        }

        sb.Append(Legend(m));

        sb.Append("<input class=\"dc-r\" type=\"radio\" name=\"dc-hl\" id=\"dch-none\" checked>");
        foreach (var n in m.Nodes)
            sb.Append("<input class=\"dc-r\" type=\"radio\" name=\"dc-hl\" id=\"dch-").Append(n.Token).Append("\">");

        sb.Append(InfoBar(m));
        sb.Append(Canvas(m));
        sb.Append("</section>");
        return sb.ToString();
    }

    private static string Metric(int n, string label)
        => $"<span><b>{n}</b> {E(label)}</span>";

    private static string Legend(DealChainUtils.ChainModel m)
    {
        var sb = new StringBuilder();
        sb.Append("<div class=\"dc-legend\">");
        foreach (var key in m.UsedKeys)
        {
            sb.Append("<span class=\"dc-lg\"><i class=\"dc-line dc-lgl-").Append(key).Append("\"></i>")
              .Append(E(LabelOfKey(key))).Append("</span>");
        }
        sb.Append("<span class=\"dc-sep\"></span>")
          .Append("<span class=\"dc-lg\"><i class=\"dc-sw dc-sw-step\"></i>").Append(E(App.Translations.Chain.EngineStep)).Append("</span>")
          .Append("<span class=\"dc-lg\"><i class=\"dc-sw dc-sw-sys\"></i>").Append(E(App.Translations.Chain.SystemStep)).Append("</span>")
          .Append("<span class=\"dc-lg\"><i class=\"dc-sw dc-sw-cancel\"></i>").Append(E(App.Translations.Chain.CancelledActivity)).Append("</span>")
          .Append("</div>");
        return sb.ToString();
    }

    private static string InfoBar(DealChainUtils.ChainModel m)
    {
        var sb = new StringBuilder();
        sb.Append("<div class=\"dc-infobar\"><label for=\"dch-none\" class=\"dc-showall\">").Append(E(App.Translations.Chain.ShowAll)).Append("</label>")
          .Append("<div class=\"dc-info dc-info-none dc-hint\">").Append(E(App.Translations.Chain.Hint)).Append("</div>");

        foreach (var n in m.Nodes)
        {
            var children = n.ChildIds.Count;
            sb.Append("<div class=\"dc-info dc-info-").Append(n.Token).Append("\">")
              .Append("<strong>").Append(E(n.Name)).Append("</strong>")
              .Append("<span>").Append(E(n.IsStep ? App.Translations.Chain.StepPrefix + " · " + n.StepLabel : n.TypeLabel)).Append("</span>")
              .Append("<span class=\"dc-st dc-st-").Append(StateKeyOf(n)).Append("\">").Append(E(StatusTextOf(n))).Append("</span>")
              .Append("<span>").Append(E(Texts.Format(App.Translations.Chain.Created, n.Created.ToString("d. M. yyyy")))).Append("</span>");

            if (n.PlannedTo.HasValue)
                sb.Append("<span>").Append(E(Texts.Format(App.Translations.Chain.Planned, n.PlannedTo.Value.ToString("d. M. yyyy")))).Append("</span>");
            if (!string.IsNullOrWhiteSpace(n.AssignedTo))
                sb.Append("<span>").Append(E(Texts.Format(App.Translations.Chain.AssignedTo, n.AssignedTo))).Append("</span>");
            if (!string.IsNullOrWhiteSpace(n.TemplateName))
                sb.Append("<span>").Append(E(Texts.Format(App.Translations.Chain.Template, n.TemplateName))).Append("</span>");
            if (!string.IsNullOrWhiteSpace(n.DocumentNumber))
                sb.Append("<span>").Append(E(Texts.Format(App.Translations.Chain.Document, n.DocumentNumber))).Append("</span>");

            sb.Append("<span class=\"dc-rr\">").Append(E(n.OriginDetail)).Append("</span>")
              .Append("<span>").Append(children).Append(" ")
              .Append(Plural(children, App.Translations.Chain.FollowUpOne, App.Translations.Chain.FollowUpFew, App.Translations.Chain.FollowUpMany)).Append("</span>");

            if (!string.IsNullOrWhiteSpace(n.Error))
                sb.Append("<span class=\"dc-err\">").Append(E(Shorten(n.Error, 220))).Append("</span>");
            if (!string.IsNullOrWhiteSpace(n.Url))
                sb.Append("<a href=\"").Append(n.Url).Append("\">open</a>");

            sb.Append("</div>");
        }
        sb.Append("</div>");
        return sb.ToString();
    }

    private static string Canvas(DealChainUtils.ChainModel m)
    {
        var sb = new StringBuilder();
        var w = N(m.CanvasW);
        var h = N(m.CanvasH);

        sb.Append("<div class=\"dc-wrap\"><div class=\"dc-canvas\" style=\"width:").Append(w)
          .Append("px;height:").Append(h).Append("px\">");

        foreach (var c in m.Columns)
            sb.Append(Seg("dc-colline", c.X - DealChainUtils.GX / 2, DealChainUtils.MT, 1, m.CanvasH - DealChainUtils.MB - DealChainUtils.MT));
        if (m.BandSeparatorY > 0)
            sb.Append(Seg("dc-bandsep", 10, m.BandSeparatorY, m.CanvasW - 20, 1));

        var byId = m.Nodes.ToDictionary(n => n.Id);
        foreach (var e in m.Edges)
        {
            if (!byId.TryGetValue(e.FromId, out var from) || !byId.TryGetValue(e.ToId, out var to))
                continue;
            var cls = "dc-edge from-" + from.Token + " to-" + to.Token + " dc-e-" + e.Key
                + (from.Cancelled || to.Cancelled ? " is-cancel" : "");
            sb.Append(EdgeHtml(cls, from, to));
        }

        foreach (var e in m.Edges)
        {
            if (string.IsNullOrWhiteSpace(e.Label)
                || !byId.TryGetValue(e.FromId, out var from) || !byId.TryGetValue(e.ToId, out var to))
                continue;
            var down = Downward(from, to);
            var x = down ? from.X + 38 : (from.X + from.W + to.X) / 2;
            var y = down ? (from.Y + from.H + to.Y) / 2 - 6 : (from.Y + from.H / 2 + to.Y + to.H / 2) / 2 - 16;
            sb.Append("<div class=\"dc-elbl dc-lbl-").Append(e.Key).Append(" from-").Append(from.Token)
              .Append(" to-").Append(to.Token).Append(down ? "" : " dc-mid").Append("\" style=\"left:").Append(N(x))
              .Append("px;top:").Append(N(y)).Append("px\">").Append(E(e.Label)).Append("</div>");
        }

        sb.Append(TimeStrip(m));

        foreach (var n in m.Nodes)
            sb.Append(Node(n));

        sb.Append("</div></div>");
        return sb.ToString();
    }

    private static string TimeStrip(DealChainUtils.ChainModel m)
    {
        var sb = new StringBuilder();
        foreach (var c in m.Columns)
        {
            if (string.IsNullOrEmpty(c.Label))
                continue;
            sb.Append("<div class=\"dc-when\" style=\"left:").Append(N(c.X)).Append("px;top:")
              .Append(N(DealChainUtils.MT)).Append("px;width:").Append(N(DealChainUtils.WB))
              .Append("px\">").Append(E(c.Label)).Append("</div>");
        }
        return sb.ToString();
    }

    private static string Seg(string cls, double x, double y, double w, double h)
        => "<div class=\"" + cls + "\" style=\"left:" + N(x) + "px;top:" + N(y) + "px;width:" + N(Math.Max(w, 1))
         + "px;height:" + N(Math.Max(h, 1)) + "px\"></div>";

    private static string EdgeHtml(string cls, DealChainUtils.ChainNode from, DealChainUtils.ChainNode to)
    {
        var sb = new StringBuilder();
        const double t = 2;
        if (Downward(from, to))
        {
            var x1 = from.X + 30; var y1 = from.Y + from.H;
            var x2 = to.X + 30;   var y2 = to.Y - 6;
            var my = (y1 + y2) / 2;
            sb.Append(Seg(cls + " v", x1, y1, t, my - y1));
            if (Math.Abs(x2 - x1) > 1) sb.Append(Seg(cls + " h", Math.Min(x1, x2), my, Math.Abs(x2 - x1) + t, t));
            sb.Append(Seg(cls + " v", x2, my, t, y2 - my));
            sb.Append("<div class=\"" + cls + " dc-arrow down\" style=\"left:" + N(x2 - 4) + "px;top:" + N(y2) + "px\"></div>");
        }
        else
        {
            var x1 = from.X + from.W; var y1 = from.Y + from.H / 2;
            var x2 = to.X - 7;        var y2 = to.Y + to.H / 2;
            var mx = x1 + Math.Max(16, Math.Min(60, (x2 - x1) / 2));
            sb.Append(Seg(cls + " h", x1, y1, mx - x1, t));
            if (Math.Abs(y2 - y1) > 1) sb.Append(Seg(cls + " v", mx, Math.Min(y1, y2), t, Math.Abs(y2 - y1) + t));
            sb.Append(Seg(cls + " h", mx, y2, x2 - mx, t));
            sb.Append("<div class=\"" + cls + " dc-arrow right\" style=\"left:" + N(x2) + "px;top:" + N(y2 - 4) + "px\"></div>");
        }
        return sb.ToString();
    }

    private static bool Downward(DealChainUtils.ChainNode from, DealChainUtils.ChainNode to)
        => to.X < from.X + from.W;

    private static string Node(DealChainUtils.ChainNode n)
    {
        var sb = new StringBuilder();
        var cls = "dc-node dc-node-" + n.Token + (n.IsStep ? " is-step" : " " + TypeClass(n.TypeCode))
                + (n.IsSystem ? " is-system" : "") + (n.Cancelled ? " is-cancel" : "");

        sb.Append("<label class=\"").Append(cls).Append("\" for=\"dch-").Append(n.Token)
          .Append("\" style=\"left:").Append(N(n.X)).Append("px;top:").Append(N(n.Y))
          .Append("px;width:").Append(N(n.W)).Append("px;height:").Append(N(n.H)).Append("px\" title=\"")
          .Append(E(n.Name)).Append("\">");

        if (n.IsStep)
        {
            sb.Append("<span class=\"dc-ntype\">").Append(E(App.Translations.Chain.NodeStep)).Append(" · ").Append(E(n.StepLabel))
              .Append(n.IsSystem ? " · " + E(App.Translations.Chain.NodeSystem) : "").Append("</span>")
              .Append("<span class=\"dc-nname dc-one\">").Append(E(n.ShortName)).Append("</span>")
              .Append("<span class=\"dc-st dc-st-").Append(StateKeyOf(n)).Append("\">")
              .Append(E(StatusTextOf(n))).Append("</span>");
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(n.OriginLabel))
                sb.Append("<span class=\"dc-badge\"><span class=\"dc-bg ").Append(BadgeClass(n.Origin))
                  .Append("\">").Append(E(Shorten(n.OriginLabel, 28))).Append("</span></span>");

            sb.Append("<span class=\"dc-ntop\"><span class=\"dc-ntype\">").Append(E(n.TypeLabel)).Append("</span>");
            if (n.PlannedTo.HasValue)
                sb.Append("<span class=\"dc-ndate\">").Append(n.PlannedTo.Value.ToString("d. M.")).Append("</span>");
            sb.Append("</span>");

            sb.Append("<span class=\"dc-nname\">").Append(E(n.Name)).Append("</span>");
            sb.Append("<span class=\"dc-nfoot\"><span class=\"dc-st dc-st-").Append(StateKeyOf(n)).Append("\">")
              .Append(E(StatusTextOf(n))).Append("</span>");
            if (!string.IsNullOrWhiteSpace(n.DocumentNumber))
                sb.Append("<span class=\"dc-ndoc\">").Append(E(n.DocumentNumber)).Append("</span>");
            sb.Append("</span>");
        }

        sb.Append("</label>");
        return sb.ToString();
    }

    private static string StateKeyOf(DealChainUtils.ChainNode n)
    {
        if (!n.IsStep) return DealChainUtils.Key(n.StateCode);
        switch (n.Step)
        {
            case DealChainUtils.StepStatus.Done: return "STEPDONE";
            case DealChainUtils.StepStatus.Failed: return "STEPFAIL";
            case DealChainUtils.StepStatus.Cancelled: return "CANCEL";
            case DealChainUtils.StepStatus.Running: return "RUNNING";
            case DealChainUtils.StepStatus.Waiting: return "WAITING";
            default: return "NEW";
        }
    }

    private static string StatusTextOf(DealChainUtils.ChainNode n)
    {
        if (!n.IsStep)
            return string.IsNullOrWhiteSpace(n.StateLabel) ? "?" : n.StateLabel;
        switch (n.Step)
        {
            case DealChainUtils.StepStatus.Done: return App.Translations.Chain.StatusDone;
            case DealChainUtils.StepStatus.Running: return App.Translations.Chain.StatusRunning;
            case DealChainUtils.StepStatus.Waiting: return App.Translations.Chain.StatusWaiting;
            case DealChainUtils.StepStatus.Failed: return App.Translations.Chain.StatusError;
            case DealChainUtils.StepStatus.Cancelled: return App.Translations.Chain.StatusCancelled;
            default: return App.Translations.Chain.StatusTodo;
        }
    }

    private static string TypeClass(string code)
    {
        switch (code)
        {
            case "Meeting": return "t-meeting";
            case "PhoneCall": return "t-call";
            case "Task": return "t-task";
            case "OutgoingEmail":
            case "IncomingEmail": return "t-email";
            case "Document": return "t-offer";
            case "Note": return "t-note";
            case "API": return "t-api";
            default: return "t-other";
        }
    }

    private static string BadgeClass(DealChainUtils.Origin origin)
    {
        switch (origin)
        {
            case DealChainUtils.Origin.Inquiry: return "b-inquiry";
            case DealChainUtils.Origin.Webhook: return "b-hook";
            case DealChainUtils.Origin.Booking: return "b-hook";
            case DealChainUtils.Origin.Manual: return "b-manual";
            case DealChainUtils.Origin.StageEntry: return "b-stage";
            case DealChainUtils.Origin.External: return "b-ext";
            case DealChainUtils.Origin.Rule:
            case DealChainUtils.Origin.Implicit: return "b-ai";
            default: return "b-other";
        }
    }

    private static string Shorten(string text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var single = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return single.Length <= max ? single : single.Substring(0, max - 1) + "…";
    }

    private static string Css(DealChainUtils.ChainModel m)
    {
        var css = new StringBuilder();
        css.Append(StaticCss);

        var keys = new HashSet<string>(m.UsedKeys, StringComparer.OrdinalIgnoreCase);
        foreach (var n in m.Nodes) keys.Add(StateKeyOf(n));
        keys.Add("RUNNING");
        keys.Add("WAITING");

        foreach (var key in keys)
        {
            var color = KeyColors.TryGetValue(key, out var c) ? c
                : key == "RUNNING" ? "#7cc4f0" : key == "WAITING" ? "#f0c977" : "#7d8aa0";
            css.Append(".deal-chain .dc-e-").Append(key).Append("{--edge:").Append(color).Append("}");
            if (KeyDashes.TryGetValue(key, out var dash))
                css.Append(".deal-chain .dc-edge.dc-e-").Append(key).Append(".h{background:none;border-top:2px dashed var(--edge)}.deal-chain .dc-edge.dc-e-").Append(key).Append(".v{background:none;border-left:2px dashed var(--edge)}");
            css.Append(".deal-chain .dc-lbl-").Append(key).Append("{color:").Append(color).Append("}");
            css.Append(".deal-chain .dc-lgl-").Append(key).Append("{border-top-color:").Append(color).Append("}");
            css.Append(".deal-chain .dc-st-").Append(key).Append("{color:").Append(color)
               .Append(";border:1px solid ").Append(color).Append(";background:rgba(255,255,255,.04)}");
        }

        var byId = m.Nodes.ToDictionary(n => n.Id);
        foreach (var n in m.Nodes)
        {
            var sel = "#dch-" + n.Token + ":checked";
            var related = new HashSet<string> { n.Token };
            if (n.ParentId.HasValue && byId.TryGetValue(n.ParentId.Value, out var parent))
                related.Add(parent.Token);
            foreach (var childId in n.ChildIds)
                if (byId.TryGetValue(childId, out var child)) related.Add(child.Token);

            css.Append(sel).Append(" ~ .dc-wrap .dc-node{opacity:.2;filter:saturate(.4)}");
            css.Append(sel).Append(" ~ .dc-wrap .dc-edge{opacity:.06}");
            css.Append(sel).Append(" ~ .dc-wrap .dc-elbl{opacity:.08}");
            css.Append(string.Join(",", related.Select(t => sel + " ~ .dc-wrap .dc-node-" + t)))
               .Append("{opacity:1;filter:none}");
            css.Append(sel).Append(" ~ .dc-wrap .dc-node-").Append(n.Token)
               .Append("{outline:2px solid ").Append(Accent).Append(";outline-offset:2px}");
            css.Append(sel).Append(" ~ .dc-wrap .dc-edge.from-").Append(n.Token).Append(",")
               .Append(sel).Append(" ~ .dc-wrap .dc-edge.to-").Append(n.Token).Append("{opacity:1}");
            css.Append(sel).Append(" ~ .dc-wrap .dc-elbl.from-").Append(n.Token).Append(",")
               .Append(sel).Append(" ~ .dc-wrap .dc-elbl.to-").Append(n.Token).Append("{opacity:1}");
            css.Append(sel).Append(" ~ .dc-infobar .dc-hint{display:none}");
            css.Append(sel).Append(" ~ .dc-infobar .dc-info-").Append(n.Token).Append("{display:flex}");
        }

        return css.ToString();
    }

    private const string StaticCss = @"
.deal-chain{--acc:#e9a23b;--edge:#7d8aa0;--bg:#131b1f;--panel:#1a2328;--ink:#e6ebea;--muted:#9aa7ac;box-sizing:border-box;background:var(--bg);color:var(--ink);font-family:""Segoe UI"",Arial,sans-serif;padding:20px;border-radius:12px}
.deal-chain *{box-sizing:border-box}
.deal-chain .dc-r{position:absolute;opacity:0;width:0;height:0;pointer-events:none}
.deal-chain .dc-head{display:flex;justify-content:space-between;align-items:flex-end;gap:16px;margin-bottom:12px;flex-wrap:wrap}
.deal-chain .dc-head h1{margin:0;font-size:22px}
.deal-chain .dc-eyebrow{margin:0;color:var(--acc);font-size:11px;font-weight:800;letter-spacing:.09em;text-transform:uppercase}
.deal-chain .dc-sub{margin:4px 0 0;color:var(--muted);font-size:12px}
.deal-chain .dc-metrics{display:flex;gap:8px;flex-wrap:wrap}
.deal-chain .dc-metrics span{background:var(--panel);border:1px solid #2a3340;border-radius:8px;padding:6px 10px;font-size:12px;white-space:nowrap}
.deal-chain .dc-legend{display:flex;flex-wrap:wrap;gap:8px 14px;align-items:center;font-size:12px;margin:6px 0 10px;color:var(--muted)}
.deal-chain .dc-lg{display:inline-flex;align-items:center;gap:6px;white-space:nowrap}
.deal-chain .dc-line{width:22px;height:0;border-top:2px solid var(--edge);display:inline-block}
.deal-chain .dc-sw{width:12px;height:12px;border-radius:3px;display:inline-block;border:1px solid #2c3644;background:var(--panel)}
.deal-chain .dc-sw-step{background:#222a35;border-left:3px solid #5f6d7e}
.deal-chain .dc-sw-sys{background:#232d3a;opacity:.8}
.deal-chain .dc-sw-cancel{border-style:dashed;opacity:.5}
.deal-chain .dc-sep{width:1px;height:16px;background:#2a3340}
.deal-chain .dc-note{border:1px solid #2a3340;background:var(--panel);border-radius:10px;padding:12px 14px;font-size:13px;color:var(--muted)}
.deal-chain .dc-warn{margin:0 0 12px;border:1px solid #4a2f2c;background:#2a1c1a;border-radius:10px;padding:10px 12px;font-size:12px;color:#ffb4a8}
.deal-chain .dc-warn b{color:#ff9d92}.deal-chain .dc-warn ul{margin:6px 0 0;padding-left:18px}
.deal-chain .dc-infobar{display:flex;align-items:center;gap:10px;flex-wrap:wrap;margin:2px 0 12px;min-height:34px}
.deal-chain .dc-info{display:none;align-items:center;gap:8px;flex-wrap:wrap;background:var(--panel);border:1px solid #2a3340;border-radius:8px;padding:8px 12px;font-size:12px}
.deal-chain .dc-info strong{font-size:13px}.deal-chain .dc-info span{color:var(--muted)}
.deal-chain .dc-info a{color:var(--acc);text-decoration:none;border:1px solid #2a3340;border-radius:6px;padding:2px 8px}
.deal-chain .dc-info .dc-rr{color:var(--ink);background:#131b1f;border:1px solid #2a3340;border-radius:6px;padding:2px 8px}
.deal-chain .dc-info .dc-err{color:#ff9d92}
.deal-chain .dc-info-none{display:flex;color:var(--muted)}
.deal-chain .dc-showall{cursor:pointer;color:var(--acc);border:1px solid #2a3340;border-radius:6px;padding:3px 8px;font-size:12px}
.deal-chain .dc-wrap{overflow:auto;max-height:640px;border:1px solid #222b36;border-radius:10px;background:#131b1f}
.deal-chain .dc-canvas{position:relative}
.deal-chain .dc-edge{position:absolute;background:var(--edge);opacity:.7;pointer-events:none;transition:opacity .15s}
.deal-chain .dc-edge.is-cancel{opacity:.22}
.deal-chain .dc-arrow{width:0;height:0;background:none}
.deal-chain .dc-arrow.right{border-top:5px solid transparent;border-bottom:5px solid transparent;border-left:8px solid var(--edge)}
.deal-chain .dc-arrow.down{border-left:5px solid transparent;border-right:5px solid transparent;border-top:8px solid var(--edge)}
.deal-chain .dc-colline{position:absolute;background:#1c2430;pointer-events:none}
.deal-chain .dc-bandsep{position:absolute;border-top:1px dashed #2a3340;background:none;pointer-events:none}
.deal-chain .dc-elbl{position:absolute;font-size:10px;font-weight:700;white-space:nowrap;background:#131b1f;padding:0 3px;border-radius:3px;pointer-events:none;transition:opacity .15s}
.deal-chain .dc-elbl.dc-mid{transform:translateX(-50%)}
.deal-chain .dc-when{position:absolute;font-size:10px;font-weight:800;letter-spacing:.05em;text-transform:uppercase;color:#5f6d7e;white-space:nowrap;pointer-events:none}
.deal-chain .dc-node{position:absolute;display:flex;flex-direction:column;justify-content:center;gap:3px;padding:8px 12px;background:var(--panel);border:1px solid #2c3644;border-radius:10px;cursor:pointer;box-shadow:0 4px 14px rgba(0,0,0,.35);transition:opacity .15s;overflow:visible}
.deal-chain .dc-node:hover{border-color:var(--acc)}
.deal-chain .dc-ntop{display:flex;align-items:baseline;justify-content:space-between;gap:6px}
.deal-chain .dc-ntype{font-size:9px;font-weight:800;letter-spacing:.05em;text-transform:uppercase;color:var(--muted)}
.deal-chain .dc-ndate{font-size:10px;color:var(--muted);white-space:nowrap}
.deal-chain .dc-nname{font-size:12.5px;line-height:1.25;font-weight:600;display:-webkit-box;-webkit-line-clamp:2;-webkit-box-orient:vertical;overflow:hidden}
.deal-chain .dc-nname.dc-one{-webkit-line-clamp:1;font-size:11.5px}
.deal-chain .dc-nfoot{display:flex;align-items:center;gap:6px;flex-wrap:nowrap;overflow:hidden}
.deal-chain .dc-ndoc{font-size:10px;color:var(--muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
.deal-chain .dc-st{display:inline-block;padding:1px 7px;border-radius:999px;font-size:10px;font-weight:800;letter-spacing:.03em;white-space:nowrap;align-self:flex-start}
.deal-chain .dc-node.t-meeting{border-left:4px solid #4a90e2}
.deal-chain .dc-node.t-call{border-left:4px solid #2bb3a3}
.deal-chain .dc-node.t-task{border-left:4px solid #d9a63c}
.deal-chain .dc-node.t-email{border-left:4px solid #9b6ff0}
.deal-chain .dc-node.t-offer{border-left:4px solid #e2685c}
.deal-chain .dc-node.t-note{border-left:4px solid #6aa05e}
.deal-chain .dc-node.t-api{border-left:4px solid #4a90e2}
.deal-chain .dc-node.t-other{border-left:4px solid #5f6d7e}
.deal-chain .dc-node.is-step{background:#222a35;border-left:3px solid #5f6d7e;padding:6px 10px;gap:2px}
.deal-chain .dc-node.is-system{background:#232d3a;opacity:.8}
.deal-chain .dc-node.is-cancel{opacity:.5;border-style:dashed}
.deal-chain .dc-badge{position:absolute;top:-9px;left:10px;right:10px;display:flex;gap:4px;pointer-events:none}
.deal-chain .dc-bg{font-size:9px;font-weight:800;letter-spacing:.03em;padding:2px 7px;border-radius:999px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;max-width:100%}
.deal-chain .b-inquiry{background:#123a2e;color:#67e0b0;border:1px solid #1c5a46}
.deal-chain .b-manual{background:#2a2140;color:#c3a8ff;border:1px solid #3c2f5e}
.deal-chain .b-ai{background:#12303a;color:#7cd4e8;border:1px solid #1c4c5a}
.deal-chain .b-hook{background:#3a2c12;color:#f0c977;border:1px solid #5a4620}
.deal-chain .b-stage{background:#1c2a44;color:#8cc2ff;border:1px solid #2c3f63}
.deal-chain .b-ext{background:#2a2f36;color:#93a1b3;border:1px solid #3a424c}
.deal-chain .b-other{background:#2a323d;color:#aab6c4;border:1px solid #3a424c}
";
}
