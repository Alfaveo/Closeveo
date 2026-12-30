namespace Closeveo;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

public static class Transcription
{

    public sealed class AudioResult
    {
        public const string FinishStop = "stop";
        public const string FinishLength = "length";

        public const string FinishCoverage = "coverage";

        public const string FinishRefused = "refused";

        public string Text = "";
        public string FinishReason = "";
        public int? ThinkingTokens;
        public int? OutputTokens;

        public int? PromptTokens;
        public decimal? Cost;

        public string Model;
        public int Parts = 1;

        public bool Truncated => Text.Length > 0 && !string.Equals(FinishReason, FinishStop, StringComparison.OrdinalIgnoreCase);

        public static AudioResult Complete(string text) => new AudioResult { Text = text ?? "", FinishReason = FinishStop };
    }

    internal const int MinUsableTranscriptChars = 8;

    internal const int InlineAudioLimitBytes = 50 * 1024 * 1024;

    internal const double AudioPartMaxSeconds = 1800;

    internal const double RefusalPartMaxSeconds = 300;

    internal static bool SplitsAfterRefusal(AiGatewayErrorKind kind, double duration) =>
        kind == AiGatewayErrorKind.ContentFiltered && duration > RefusalPartMaxSeconds;

    internal static List<AudioSplitter.AudioPart> RefusalParts(byte[] audio) => AudioSplitter.SplitMp3(audio, RefusalPartMaxSeconds, InlineAudioLimitBytes);

    internal const double CoverageToleranceSeconds = 120;
    internal const double CoverageToleranceRatio = 0.1;

    private const string TranscriptionThinkingLevel = "low";

    internal static AudioResult TranscribeRecording(AppDatabase db, Activity call,
            Jetveo.Runtime.Api.Documents.IDocumentRevision revision, PromptSetting prompt, bool useBackup = false)
    {
        if (revision == null)
            throw new BusinessException(App.Translations.Calls.CallHasRecording);

        var names = CrmNames.Of(call);
        var callerName = names.Seller ?? "";
        var recipientName = names.Contact ?? "";
        var customerCompany = names.Company ?? "";

        var dealProduct = call?.Deal?.Product;
        var sellerOrganisation = ActivityUtils.NullIfBlank(ProductFamilyUtils.Root(dealProduct)?.Name)
                    ?? ActivityUtils.NullIfBlank(dealProduct?.Name)
                    ?? "";

        var audio = revision.Content;
        var fileName = revision.FileName ?? "";
        var mimeType = AudioMimeFromFileName(fileName) ?? AudioSplitter.SniffAudioMime(audio);
        if (mimeType == null)
        {
            App.Log.Warning($"TranscribeRecording: '{call?.Name}' — attachment '{fileName}' has an unknown "
                + "extension, sending it to the model as audio/mp3.");
            mimeType = "audio/mp3";
        }

        try
        {
            return ActivityAi.RunAiTracked(db, call, () =>
                        {
                            var result = GenerateTranscriptFromAudio(db, audio, fileName, mimeType, prompt, callerName, recipientName, sellerOrganisation, customerCompany, useBackup);

                            if (string.IsNullOrWhiteSpace(result?.Text))
                                throw new BusinessException(
                    "The recording transcript came back empty even after retrying. Please try again.");

                            return result;
                        });
        }
        catch (AiGatewayException ex)
        {

            App.Log.Error($"TranscribeRecording: transcription for '{call?.Name}' failed — file '{fileName}', "
                + $"{audio?.Length ?? 0} bytes, mime {mimeType}.", ex);
            throw new BusinessException(MapTranscriptFailure(ex, fileName, mimeType, audio?.Length ?? 0));
        }
    }

    internal static string MapTranscriptFailure(AiGatewayException ex, string fileName, string mimeType, long bytes = 0)
    {
        var text = ((ex.Message ?? "") + " " + (ex.ErrorCode ?? "")).ToLowerInvariant();
        var isFormat = ex.Kind == AiGatewayErrorKind.BadRequest
                    && (text.Contains("invalid_argument") || text.Contains("mime") || text.Contains("format")
                        || text.Contains("decod") || text.Contains("audio") || text.Contains("file"));
        var megabytes = (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture);

        switch (ex.Kind)
        {
            case AiGatewayErrorKind.RequestTooLarge:
                return $"Transcription failed: the recording '{fileName}' ({megabytes} MB) is over the size the model accepts "
                                     + "in one request and could not be split automatically. Convert it to MP3 (which is split automatically) "
                                     + "or attach a shorter recording.";
            case AiGatewayErrorKind.ContentFiltered:
                return $"Transcription failed: the model refused to process the recording's content ({ex.ErrorCode ?? "content filter"}). "
                                     + $"{ActivityRecovery.PermanentFailureMarker} — please fill in the transcript manually.";
            case AiGatewayErrorKind.EmptyResponse:
                return $"Transcription failed: the model heard nothing usable in '{fileName}'. Check that the recording has sound, "
                                     + "or fill in the transcript manually.";
            case AiGatewayErrorKind.Auth:
            case AiGatewayErrorKind.Quota:
            case AiGatewayErrorKind.Permission:
            case AiGatewayErrorKind.ModelNotFound:
                return $"The AI gateway refused the transcription request ({ex.Kind}: {ex.ErrorCode ?? ex.Model ?? "-"}). "
                                     + "Check the AIGateway feature (key, budget, model name).";
        }

        if (isFormat)
            return $"Transcription failed: the model rejected the recording format of '{fileName}' (sent as {mimeType}). "
                             + "Convert the recording to MP3 or WAV and attach it again.";

        return $"The recording transcription failed ({ex.ErrorCode ?? ex.Kind.ToString()}). Please try again.";
    }

    private static readonly Dictionary<string, string> AudioMimeByExtension =
    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".mp3"] = "audio/mp3",
        [".mpeg"] = "audio/mpeg",
        [".mpga"] = "audio/mpeg",
        [".wav"] = "audio/wav",
        [".wave"] = "audio/wav",
        [".aiff"] = "audio/aiff",
        [".aif"] = "audio/aiff",
        [".aac"] = "audio/aac",
        [".flac"] = "audio/flac",
        [".ogg"] = "audio/ogg",
        [".oga"] = "audio/ogg",
        [".opus"] = "audio/ogg",
        [".m4a"] = "audio/mp4",
        [".mp4"] = "video/mp4",
        [".m4v"] = "video/mp4",
        [".mov"] = "video/quicktime",
        [".webm"] = "video/webm",
    };

    internal static string AudioMimeFromFileName(string fileName)
    {
        var ext = System.IO.Path.GetExtension(fileName ?? "");
        return !string.IsNullOrEmpty(ext) && AudioMimeByExtension.TryGetValue(ext, out var mime) ? mime : null;
    }

    internal static Func<byte[], string, PromptSetting, string, string, AudioResult> TranscribeOverride = null;

    private static AudioResult GenerateTranscriptFromAudio(AppDatabase db, byte[] audio, string fileName, string mimeType, PromptSetting setting, string callerName, string recipientName, string sellerOrganisation = null, string customerCompany = null, bool useBackup = false)
    {
        if (audio == null || audio.Length == 0)
            throw new ArgumentException("Audio bytes must not be null or empty.", nameof(audio));

        if (TranscribeOverride != null)
            return TranscribeOverride(audio, mimeType, setting, callerName, recipientName);

        if (setting == null || string.IsNullOrWhiteSpace(setting.Prompt))
            throw new BusinessException(PromptLookup.MissingMessage(DefaultPromptFor.TRANSCRIPT, null, App.Translations.Calls.CallTranscript));

        var spec = StartSpec(AiService.ResolveSpec(setting), useBackup);

        var prompt = AppendSpeakerContext(db, setting.Prompt, callerName, recipientName, sellerOrganisation, customerCompany)
                    + TranscriptTimestampContract;

        var attempt = spec;
        while (true)
        {
            try
            {
                return SpeechTranscript.IsSpeechModel(attempt.Model)
                    ? TranscribeViaSpeechModel(db, audio, fileName, mimeType, attempt, callerName, recipientName, sellerOrganisation, customerCompany)
                    : TranscribeWithSpec(db, audio, fileName, mimeType, attempt, prompt);
            }
            catch (AiGatewayException ex) when (attempt.Backup != null && AiService.IsFallbackWorthy(ex) && !BackupTried(ex))
            {
                App.Log.Warning($"GenerateTranscriptFromAudio: {AiService.Describe(attempt)} failed on '{fileName}' "
                    + $"({ex.Kind}: {Head(ex.Message, 200)}) — retrying once with the backup model {AiService.Describe(attempt.Backup)}.");
                attempt = attempt.Backup;
            }
        }
    }

    internal static AiService.ModelSpec StartSpec(AiService.ModelSpec spec, bool useBackup)
    {
        if (!useBackup)
            return spec;
        return spec?.Backup ?? throw new BusinessException(App.Translations.Calls.NoTranscriptBackup);
    }

    internal static AudioResult TranscribeWithSpec(AppDatabase db, byte[] audio, string fileName, string mimeType,
            AiService.ModelSpec spec, string prompt)
    {
        var model = AiGatewayClient.ModelOf(spec);
        if (!HearsAudio(model))

            throw new BusinessException(Texts.Format(App.Translations.Calls.TranscriptModelDeaf, spec.Source, model));

        return TranscribeViaAudioModel(db, audio, fileName, mimeType, spec, prompt);
    }

    internal const double MinConversationSeconds = 20;

    internal static bool IsTooShortToTranscribe(double durationSec) => durationSec > 0 && durationSec < MinConversationSeconds;

    internal const string NoConversationMarker = "[No conversation:";

    internal static string NoConversationText(double durationSec) =>
        $"<p>[00:00] {NoConversationMarker} the recording is only {durationSec:0} s long (ringing, busy signal or voicemail). It was not transcribed.]</p>";

    internal static bool IsNoConversation(string transcript) =>
        !string.IsNullOrWhiteSpace(transcript)
        && transcript.Contains(NoConversationMarker)
        && ActivityEvidence.PlainText(transcript).Length < 400;

    internal static bool HearsAudio(string model) => AiGatewayClient.ProviderOf(model) == "gemini";

    private const int SpeechParallelParts = 6;

    private static AudioResult TranscribeViaSpeechModel(AppDatabase db, byte[] audio, string fileName, string mimeType,
            AiService.ModelSpec spec, string callerName, string recipientName, string sellerOrganisation, string customerCompany)
    {
        var model = AiGatewayClient.ModelOf(spec);
        var duration = AudioSplitter.Mp3DurationSeconds(audio);
        if (IsTooShortToTranscribe(duration))
        {
            App.Log.Info($"Transcription: '{fileName}' is {duration:0} s long, under {MinConversationSeconds:0} s - not transcribed (no conversation).");
            return AudioResult.Complete(NoConversationText(duration));
        }

        var windows = AudioSplitter.WindowsMp3(audio, SpeechTranscript.PartSeconds, SpeechTranscript.OverlapSeconds);
        if (windows.Count == 0)
        {
            if (audio.Length > InlineAudioLimitBytes)
                throw new AiGatewayException($"The recording '{fileName}' is {audio.Length} bytes and not an MP3 that can be split automatically.")
                {
                    Kind = AiGatewayErrorKind.RequestTooLarge,
                    Model = model,
                };

            App.Log.Warning($"Transcription: '{fileName}' is not an MP3 - it goes to {model} in one piece, where speech can be left out.");
            windows.Add(new AudioSplitter.AudioWindow { Length = audio.Length, CoreEnd = double.MaxValue });
        }

        var vocabulary = new[] { recipientName, customerCompany, callerName, sellerOrganisation }
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).Distinct().ToArray();
        var tags = AiGatewayClient.Tags(spec.Source, model, "transcript");
        var requests = windows.Select(w => new AiGatewayClient.SpeechRequest
        {
            Model = model,
            Audio = () => audio.AsSpan(w.Offset, w.Length).ToArray(),
            MimeType = SpeechTranscript.AudioMime(mimeType),
            Languages = SpeechTranscript.Languages,
            Vocabulary = vocabulary,
            Tags = tags,
            Timeout = AiGatewayClient.AudioTimeoutFor(windows.Count == 1 ? duration : SpeechTranscript.PartSeconds),
        }).ToList();

        var words = new List<SpeechTranscript.Word>();
        var gaps = new List<(double At, string Html)>();
        var result = RecordAudioCall(db, model, null, "[speech-to-text, no prompt] vocabulary: " + string.Join("; ", vocabulary),
            $"[audio] {fileName} ({audio.Length} B, {mimeType}, {windows.Count} parts)", () =>
            {
                var parts = AiGatewayClient.TranscribeSpeech(requests, SpeechParallelParts);
                var refused = parts.Where(p => p.Refused != null).ToList();
                if (refused.Count == parts.Count)
                    throw refused[0].Refused;

                var complete = true;
                for (var i = 0; i < parts.Count; i++)
                {
                    var w = windows[i];
                    if (parts[i].Refused != null)
                        gaps.Add((w.CoreStart, RefusedPart(i + 1, parts.Count, parts[i].Refused.ErrorCode, model).Text));
                    else if (parts[i].Status != "completed")
                        complete = false;
                    words.AddRange(SpeechTranscript.PartWords(parts[i].Words, i + 1, w.StartSec, w.CoreStart, w.CoreEnd));
                }
                var silent = parts.Count(p => p.Refused == null && p.Words.Count == 0);
                App.Log.Info($"Transcription: '{fileName}' ({duration:0} s) through {model} in {parts.Count} parts: {words.Count} words, "
                    + $"{silent} parts without speech, {refused.Count} refused.");
                return new AudioResult
                {
                    Text = SpeechTranscript.VoiceInput(words),
                    FinishReason = refused.Count > 0 ? AudioResult.FinishRefused : complete ? AudioResult.FinishStop : AudioResult.FinishLength,
                    PromptTokens = parts.Aggregate((int?)null, (sum, p) => Sum(sum, p.InputTokens)),
                    OutputTokens = parts.Aggregate((int?)null, (sum, p) => Sum(sum, p.OutputTokens)),
                    Cost = parts.Any(p => p.Cost.HasValue) ? parts.Sum(p => p.Cost ?? 0) : (decimal?)null,
                    Model = model,
                    Parts = parts.Count,
                };
            });

        var voices = words.Count < SpeechTranscript.MinConversationWords ? null : NameVoices(db, result.Text, fileName, callerName, recipientName);
        var seller = string.IsNullOrWhiteSpace(callerName) || string.IsNullOrWhiteSpace(sellerOrganisation)
            ? callerName : $"{callerName.Trim()} ({sellerOrganisation.Trim()})";
        result.Text = SpeechTranscript.Render(words, voices, seller, recipientName, duration);
        foreach (var gap in gaps)
            result.Text += "\n" + gap.Html.Replace("<p><em>", $"<p>[{SpeechTranscript.Stamp(gap.At)}] <em>");
        return result;
    }

    private static SpeechTranscript.Voices NameVoices(AppDatabase db, string turns, string fileName, string callerName, string recipientName)
    {
        try
        {
            var setting = PromptLookup.Resolve(db, DefaultPromptFor.TRANSCRIPT_VOICES, null);
            if (setting == null)
            {
                App.Log.Warning("Transcription: no global prompt on the role TRANSCRIPT_VOICES - the transcript stays without speaker names.");
                return null;
            }
            var prompt = SystemTexts.Fill(setting.Prompt,
                new Dictionary<string, string> { ["seller"] = callerName ?? "", ["customer"] = recipientName ?? "" });
            string answer;
            using (AiCostLedger.Label(setting.Name))
                answer = AiService.Run(db, AiService.ResolveSpec(setting), prompt, turns);
            var voices = SpeechTranscript.ParseVoices(answer);
            if (voices == null)
                App.Log.Warning($"Transcription: '{fileName}' - the answer naming the speakers is not the expected JSON, the transcript stays without names.");
            return voices;
        }
        catch (Exception ex)
        {
            App.Log.Warning($"Transcription: '{fileName}' - the speakers could not be named ({ex.GetType().Name}: {Head(ex.Message, 200)}).");
            return null;
        }
    }

    private static AudioResult TranscribeViaAudioModel(AppDatabase db, byte[] audio, string fileName, string mimeType,
            AiService.ModelSpec spec, string prompt)
    {
        var settings = SettingsFor(spec);
        var duration = AudioSplitter.Mp3DurationSeconds(audio);

        if (IsTooShortToTranscribe(duration))
        {
            App.Log.Info($"Transcription: '{fileName}' is {duration:0} s long, under {MinConversationSeconds:0} s - not transcribed (no conversation).");
            return AudioResult.Complete(NoConversationText(duration));
        }

        if (audio.Length > InlineAudioLimitBytes)
        {
            App.Log.Warning($"Transcription: '{fileName}' is {audio.Length} bytes, over the inline limit of {InlineAudioLimitBytes} - splitting it.");
            return TranscribeSplit(db, audio, fileName, mimeType, settings, prompt, duration);
        }

        if (SplitUpFront(duration))
        {
            var upFront = AudioSplitter.SplitMp3(audio, AudioPartMaxSeconds, InlineAudioLimitBytes);
            if (upFront.Count > 1)
            {
                App.Log.Info($"Transcription: '{fileName}' is {duration:0} s long - transcribing it in {upFront.Count} parts of at most {AudioPartMaxSeconds:0} s.");
                return TranscribeInParts(db, fileName, mimeType, settings, prompt, upFront);
            }
        }

        AudioResult result;
        try
        {
            result = TranscribeInline(db, audio, fileName, mimeType, settings, prompt, null, duration);
        }
        catch (AiGatewayException ex) when (ex.Kind == AiGatewayErrorKind.RequestTooLarge)
        {
            App.Log.Warning($"Transcription: the model refused '{fileName}' ({audio.Length} bytes) as too large - splitting it.");
            return TranscribeSplit(db, audio, fileName, mimeType, settings, prompt, duration);
        }
        catch (AiGatewayException ex) when (SplitsAfterRefusal(ex.Kind, duration))
        {

            var parts = RefusalParts(audio);
            if (parts.Count <= 1)
                throw;
            App.Log.Warning($"Transcription: the model refused '{fileName}' as a whole ({ex.ErrorCode ?? "content_filter"}) - "
                + $"transcribing it in {parts.Count} parts, so a refused passage costs one part, not the call.");
            return TranscribeInParts(db, fileName, mimeType, settings, prompt, parts);
        }

        var overshoot = CoverageOvershoot(result.Text, duration);
        if (overshoot.HasValue)
        {
            App.Log.Warning($"Transcription: '{fileName}' - the transcript runs {overshoot.Value:0} s past the end of the "
                + $"{duration:0} s recording (model {settings.Model}); rejected as invented.");
            throw new BusinessException(OvershootMessage(fileName, duration, overshoot.Value));
        }

        var missing = CoverageGap(result.Text, duration);
        if (missing.HasValue && result.FinishReason == AudioResult.FinishStop)
        {
            App.Log.Warning($"Transcription: '{fileName}' - the transcript ends {missing.Value:0} s before the end of the "
                + $"{duration:0} s recording (model {settings.Model}).");

            if (duration > AudioPartMaxSeconds)
            {
                var parts = AudioSplitter.SplitMp3(audio, AudioPartMaxSeconds, InlineAudioLimitBytes);
                if (parts.Count > 1)
                {
                    App.Log.Warning($"Transcription: '{fileName}' - transcribing again in {parts.Count} parts of at most {AudioPartMaxSeconds:0} s.");
                    return TranscribeInParts(db, fileName, mimeType, settings, prompt, parts);
                }
            }
            result.FinishReason = AudioResult.FinishCoverage;
        }
        return result;
    }

    internal static bool SplitUpFront(double durationSec) => durationSec > AudioPartMaxSeconds + CoverageToleranceSeconds;

    private static AudioCallSettings SettingsFor(AiService.ModelSpec spec) => new AudioCallSettings
    {
        Spec = spec,
        Model = AiGatewayClient.ModelOf(spec),
        MaxTokens = spec.MaxTokens > 0 ? spec.MaxTokens : 64000,
        Temperature = spec.Temperature ?? 0.5,
        Effort = string.IsNullOrWhiteSpace(spec.Thinking) ? TranscriptionThinkingLevel : spec.Thinking,
    };

    private const string BackupTriedKey = "Closeveo.Transcription.BackupTried";

    internal static bool BackupTried(Exception ex) => ex?.Data != null && ex.Data.Contains(BackupTriedKey);

    private sealed class AudioCallSettings
    {
        public AiService.ModelSpec Spec;
        public string Model;
        public int MaxTokens;
        public double Temperature;
        public string Effort;
    }

    private static AudioResult TranscribeSplit(AppDatabase db, byte[] audio, string fileName, string mimeType,
            AudioCallSettings settings, string prompt, double duration)
    {
        var parts = AudioSplitter.SplitMp3(audio, AudioPartMaxSeconds, InlineAudioLimitBytes);
        if (parts.Count <= 1)
            throw new AiGatewayException(
            $"The recording '{fileName}' is {audio.Length} bytes, over the {InlineAudioLimitBytes} bytes the model accepts in one "
                            + "request, and it is not an MP3 that can be split automatically. Convert it to MP3 and attach it again.")
            {
                Kind = AiGatewayErrorKind.RequestTooLarge,
                Model = settings.Model,
            };
        return TranscribeInParts(db, fileName, mimeType, settings, prompt, parts);
    }

    private static AudioResult TranscribeInParts(AppDatabase db, string fileName, string mimeType,
            AudioCallSettings settings, string prompt, List<AudioSplitter.AudioPart> parts)
    {
        var results = new List<(AudioSplitter.AudioPart Part, AudioResult Result)>(parts.Count);
        string previousTail = null;
        AiGatewayException lastRefusal = null;
        var refused = 0;
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            var partPrompt = prompt + PartContext(i + 1, parts.Count, part.StartSec, previousTail);
            var label = $"part {i + 1}/{parts.Count}";
            AudioResult r;
            try
            {
                r = TranscribePart(db, part, fileName, mimeType, settings, partPrompt, label);
            }
            catch (AiGatewayException ex) when (ex.Kind == AiGatewayErrorKind.ContentFiltered)
            {

                App.Log.Warning($"Transcription: '{fileName}' part {i + 1}/{parts.Count} was refused by the model "
                    + $"({ex.ErrorCode ?? "content_filter"}) - the gap is marked in the transcript.");
                lastRefusal = ex;
                refused++;
                results.Add((part, RefusedPart(i + 1, parts.Count, ex.ErrorCode, settings.Model)));
                previousTail = null;
                part.Bytes = null;
                continue;
            }

            if (r.FinishReason == AudioResult.FinishStop && !PartCovered(r.Text, part.StartSec, part.DurationSec))
            {
                App.Log.Warning($"Transcription: '{fileName}' part {i + 1}/{parts.Count} does not reach the end of its "
                    + $"{part.DurationSec:0} s - the transcript is marked incomplete.");
                r.FinishReason = AudioResult.FinishCoverage;
            }

            results.Add((part, r));
            previousTail = Tail(PlainText(r.Text), 1500);

            part.Bytes = null;
        }

        if (refused == parts.Count && lastRefusal != null)
            throw lastRefusal;

        return ConcatParts(results);
    }

    private static AudioResult TranscribePart(AppDatabase db, AudioSplitter.AudioPart part, string fileName, string mimeType,
            AudioCallSettings settings, string prompt, string label)
    {
        try
        {
            return TranscribeInline(db, part.Bytes, fileName, mimeType, settings, prompt, label, part.DurationSec);
        }
        catch (AiGatewayException ex) when (ex.Kind != AiGatewayErrorKind.ContentFiltered
                                                     && settings.Spec?.Backup != null && AiService.IsFallbackWorthy(ex))
        {
            App.Log.Warning($"Transcription: '{fileName}' {label} failed on {AiService.Describe(settings.Spec)} "
                + $"({ex.Kind}: {Head(ex.Message, 200)}) - this part goes to the backup model {AiService.Describe(settings.Spec.Backup)}.");
            try
            {
                return TranscribeInline(db, part.Bytes, fileName, mimeType, SettingsFor(settings.Spec.Backup), prompt, label, part.DurationSec);
            }
            catch (AiGatewayException backupEx)
            {
                backupEx.Data[BackupTriedKey] = true;
                throw;
            }
        }
    }

    internal static AudioResult RefusedPart(int index, int count, string code, string model) => new AudioResult
    {
        Text = $"<p><em>The model refused to transcribe part {index} of {count} of the recording ({code ?? "content_filter"}); "
                + "fill it in by hand if it matters.</em></p>",
        FinishReason = AudioResult.FinishRefused,
        Model = model,
    };

    private static AudioResult TranscribeInline(AppDatabase db, byte[] audio, string fileName, string mimeType,
            AudioCallSettings settings, string prompt, string partLabel, double durationSec)
    {
        var descriptor = $"[audio] {fileName} ({audio.Length} B, {mimeType}{(partLabel == null ? "" : ", " + partLabel)})";
        App.Log.Debug($"Transcribing audio via the gateway: {audio.Length} bytes, mimeType={mimeType}, {AiService.Describe(settings.Spec)}, "
            + $"effective maxTokens={settings.MaxTokens}, reasoning_effort={settings.Effort}, mode=inline{(partLabel == null ? "" : ", " + partLabel)}; "
            + AiGatewayClient.MemoryNote());

        return RecordAudioCall(db, settings.Model, settings.Effort, prompt, descriptor, () =>
                {
                    var request = new AiGatewayClient.ChatRequest
                    {
                        Model = settings.Model,
                        UserContent = new[]
                            {
                    AiGatewayClient.ContentPart.File(audio, mimeType),
                    AiGatewayClient.ContentPart.FromText(prompt),
                        },
                        MaxTokens = settings.MaxTokens,
                        Temperature = settings.Temperature,
                        ReasoningEffort = settings.Effort,
                        Tags = AiGatewayClient.Tags(settings.Spec?.Source, settings.Model, "transcript"),

                        ThrowOnTruncation = false,
                        MinUsableChars = MinUsableTranscriptChars,
                        LowEffortOnRetry = true,
                        Timeout = AiGatewayClient.AudioTimeoutFor(durationSec),

                        RetryLongFailure = false,
                    };
                    var r = AiGatewayClient.ChatAsync(request).GetAwaiter().GetResult();

                    if (AiGatewayClient.IsRefusal(r))
                        throw new AiGatewayException(
                $"The model refused to transcribe the recording (finish_reason={r.FinishReason ?? "n/a"}, model={settings.Model}).")
                        {
                            Kind = AiGatewayErrorKind.ContentFiltered,
                            Model = settings.Model,
                            ErrorCode = r.FinishReason,
                        };

                    var finish = AiGatewayClient.ClassifyFinish(r.FinishReason, r.Text) == AiGatewayClient.FinishOutcome.Truncated
                            ? AudioResult.FinishLength
                            : AudioResult.FinishStop;
                    if (finish == AudioResult.FinishLength)
                        App.Log.Warning($"Transcription: '{fileName}' hit the output ceiling (max_tokens={settings.MaxTokens}, "
                            + $"output={r.OutputTokens?.ToString() ?? "n/a"}, reasoning={r.ReasoningTokens?.ToString() ?? "n/a"}) - the transcript is truncated.");

                    return new AudioResult
                    {
                        Text = r.Text,
                        FinishReason = finish,
                        ThinkingTokens = r.ReasoningTokens,
                        OutputTokens = r.OutputTokens,
                        PromptTokens = r.InputTokens,
                        Cost = r.Cost,
                        Model = settings.Model,
                    };
                });
    }

    private static int? Sum(int? a, int? b) => a.HasValue || b.HasValue ? (a ?? 0) + (b ?? 0) : (int?)null;

    private static AudioResult RecordAudioCall(AppDatabase db, string model, string effort,
    string prompt, string descriptor, Func<AudioResult> call)
    {
        var stats = new AiService.CallStats
        {
            Provider = AiGatewayClient.ProviderOf(model),
            Model = model,
            Thinking = effort,
            EffectiveThinking = effort,
        };
        AiService.CurrentCall.Value = stats;
        var watch = Stopwatch.StartNew();
        using var costLabel = AiCostLedger.Label("Transcription");

        var aiLog = db.AILogSet.Add(new AILog
        {
            Name = descriptor,
            Prompt = prompt,
        });

        try
        {
            var result = call();
            aiLog.Result = result.Text;
            stats.ElapsedMs = watch.ElapsedMilliseconds;

            stats.InputTokens ??= result.PromptTokens;
            stats.OutputTokens ??= result.OutputTokens;
            stats.Cost ??= result.Cost;
            stats.FinishReason ??= result.FinishReason;
            AiService.LastCallStats = stats;
            EngineQueue.RecordModelCall(db, stats, failed: false, error: null, context: AiAlerts.Context);
            return result;
        }
        catch (Exception ex)
        {
            stats.ElapsedMs = watch.ElapsedMilliseconds;
            AiService.LastCallStats = stats;
            EngineQueue.RecordModelCall(db, stats, failed: true, error: $"{ex.GetType().Name}: {ex.Message}", context: AiAlerts.Context);
            aiLog.Result = $"[FAILED] {ex.GetType().Name}: {ex.Message}";
            try
            {
                db.SaveChangesWithoutEventPropagation();
            }
            catch (Exception saveEx)
            {
                App.Log.Warning($"Transcription: could not persist the failed AILog entry: {saveEx.Message}");
            }

            AiAlerts.Report(db, ex, model);
            throw;
        }
    }

    private static readonly Regex ParagraphStamp = new Regex(

    @"<p\b[^>]*>\s*(?:<[^>/][^>]*>\s*)*(?:[^<>\[\]()]{1,80}?:\s*(?:</?[a-z][^>]*>\s*)*)??[\[(]?(?<t>\d{1,2}:\d{2}(?::\d{2})?)(?![\d:])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DataStartStamp = new Regex(
    @"data-(?:start|begin)\s*=\s*[""'](?<s>\d+(?:\.\d+)?)[""']",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static double? LastTimestampSeconds(string html)
    {
        if (string.IsNullOrEmpty(html))
            return null;
        var count = 0;
        double? max = null;
        foreach (Match m in ParagraphStamp.Matches(html))
        {
            count++;
            var seconds = StampSeconds(m.Groups["t"].Value);
            if (seconds.HasValue && (!max.HasValue || seconds.Value > max.Value))
                max = seconds;
        }
        foreach (Match m in DataStartStamp.Matches(html))
        {
            if (!double.TryParse(m.Groups["s"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                continue;
            count++;
            if (!max.HasValue || seconds > max.Value)
                max = seconds;
        }
        return count >= 3 ? max : null;
    }

    private static double? StampSeconds(string stamp)
    {
        var bits = stamp.Split(':');
        var numbers = new int[bits.Length];
        for (var i = 0; i < bits.Length; i++)
            if (!int.TryParse(bits[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
                return null;
        return bits.Length == 3
                    ? numbers[0] * 3600 + numbers[1] * 60 + numbers[2]
                    : numbers[0] * 60 + numbers[1];
    }

    private static double Tolerance(double durationSec) =>
            Math.Max(CoverageToleranceSeconds, CoverageToleranceRatio * durationSec);

    internal static double? CoverageGap(string html, double durationSec)
    {
        if (durationSec <= 0)
            return null;
        var last = LastTimestampSeconds(html);
        if (!last.HasValue)
            return null;
        var missing = durationSec - last.Value;
        return missing > Tolerance(durationSec) ? missing : (double?)null;
    }

    internal static double? CoverageOvershoot(string html, double durationSec)
    {
        if (durationSec <= 0)
            return null;
        var last = LastTimestampSeconds(html);
        if (!last.HasValue)
            return null;
        var over = last.Value - durationSec;
        return over > Math.Max(OvershootToleranceSeconds, OvershootToleranceRatio * durationSec) ? over : (double?)null;
    }

    internal const double OvershootToleranceSeconds = 30;
    internal const double OvershootToleranceRatio = 0.1;

    internal static string OvershootMessage(string fileName, double durationSec, double overshootSec) =>
            $"Transcription rejected: the transcript of '{fileName}' runs to {AudioSplitter.Clock(durationSec + overshootSec)}, "
            + $"but the recording is only {AudioSplitter.Clock(durationSec)} long - the model wrote a conversation it did not hear. "
            + $"Nothing was saved. {ActivityRecovery.PermanentFailureMarker} — if a conversation took place, fill in the transcript manually.";

    internal static bool PartCovered(string html, double partStartSec, double partDurationSec)
    {
        if (partDurationSec <= 0)
            return true;
        var last = LastTimestampSeconds(html);
        if (!last.HasValue)
            return true;
        var tolerance = Tolerance(partDurationSec);
        return last.Value >= partDurationSec - tolerance
                    || last.Value >= partStartSec + partDurationSec - tolerance;
    }

    internal static string PartContext(int index, int count, double startSec, string previousTail)
    {
        var sb = new StringBuilder();
        sb.Append("\n\nPART CONTEXT: this audio is part ").Append(index).Append(" of ").Append(count)
          .Append(" of ONE recording and starts at ").Append(AudioSplitter.Clock(startSec))
          .Append(" of it. Transcribe only what is in this part, completely, to its last word, in the same format as the whole. ")
          .Append("Do not summarise; do not describe what came before or after.");
        if (index > 1)
        {
            sb.Append(" Continue the transcript already begun: do not repeat the opening heading.");
            if (!string.IsNullOrWhiteSpace(previousTail))
                sb.Append(" The previous part ended with: \"").Append(previousTail.Replace("\"", "'")).Append("\"");
        }
        return sb.ToString();
    }

    private static readonly Regex LeadingHeading = new Regex(@"^\s*<h2\b[^>]*>.*?</h2>\s*",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    internal static AudioResult ConcatParts(IReadOnlyList<(AudioSplitter.AudioPart Part, AudioResult Result)> parts)
    {
        var sb = new StringBuilder();
        int? prompt = null, output = null, thinking = null;
        decimal? cost = null;
        var finish = AudioResult.FinishStop;
        for (var i = 0; i < parts.Count; i++)
        {
            var (part, r) = parts[i];
            var text = r.Text ?? "";
            if (i > 0)
            {
                text = LeadingHeading.Replace(text, "");
                sb.Append("\n<p><em>- part ").Append(i + 1).Append(" of ").Append(parts.Count)
                  .Append(" (from ").Append(AudioSplitter.Clock(part.StartSec)).Append(") -</em></p>\n");
            }
            sb.Append(text.Trim());
            prompt = Sum(prompt, r.PromptTokens);
            output = Sum(output, r.OutputTokens);
            thinking = Sum(thinking, r.ThinkingTokens);
            if (r.Cost.HasValue) cost = (cost ?? 0) + r.Cost.Value;
            if (r.FinishReason != AudioResult.FinishStop && finish == AudioResult.FinishStop)
                finish = r.FinishReason;
        }
        return new AudioResult
        {
            Text = sb.ToString(),
            FinishReason = finish,
            PromptTokens = prompt,
            OutputTokens = output,
            ThinkingTokens = thinking,
            Cost = cost,
            Model = parts.Count > 0 ? parts[0].Result.Model : null,
            Parts = parts.Count,
        };
    }

    private static string PlainText(string html) =>
    string.IsNullOrEmpty(html) ? "" : Regex.Replace(Regex.Replace(html, "<[^>]+>", " "), @"\s+", " ").Trim();

    private static string Tail(string text, int maxChars) =>
    string.IsNullOrEmpty(text) || text.Length <= maxChars ? text : text.Substring(text.Length - maxChars);

    private static string Head(string text, int maxChars)
    {
        var t = (text ?? "").Replace("\r", " ").Replace("\n", " ");
        return t.Length <= maxChars ? t : t.Substring(0, maxChars) + "...";
    }

    internal const string TranscriptTimestampContract = @"

TIMESTAMPS: start every paragraph of the transcript with the time of that turn in square brackets,
[mm:ss] (or [h:mm:ss] after the first hour), counted from the start of this recording.";

    internal static string AppendSpeakerContext(AppDatabase db, string prompt, string callerName, string recipientName,
    string sellerOrganisation = null, string customerCompany = null)
    {
        bool hasSeller = !string.IsNullOrWhiteSpace(callerName);
        bool hasCustomer = !string.IsNullOrWhiteSpace(recipientName);

        if (!hasSeller && !hasCustomer)
            return prompt + CrmNames.TranscriptSpellingHint(db, null, customerCompany, null);

        var seller = !hasSeller ? ""
                    : string.IsNullOrWhiteSpace(sellerOrganisation) ? callerName.Trim() : $"{callerName.Trim()} ({sellerOrganisation.Trim()})";
        var speakers = SystemTexts.Fill(SystemTexts.Get(db, DefaultPromptFor.TRANSCRIPT_SPEAKERS),
        new Dictionary<string, string> { ["seller"] = seller, ["customer"] = hasCustomer ? recipientName.Trim() : "" });
        if (!string.IsNullOrWhiteSpace(speakers))
            prompt += "\n\n" + speakers;

        return prompt + CrmNames.TranscriptSpellingHint(db, recipientName, customerCompany, callerName);
    }
}
