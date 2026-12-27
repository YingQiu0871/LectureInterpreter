using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Anthropic.Models.Messages;

using LiveCaptionsTranslator.apis;
using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator
{
    // Splits the logged captions into sections and asks the LLM configured under "OpenAI" (e.g. DeepSeek)
    // for a short summary of each section.
    //
    // How sections are cut, in order of preference:
    //   1. Slides loaded: the LLM tracks which PDF page the lecturer is on, a new page starts a new section.
    //   2. No slides: the LLM detects a clear change of topic in the transcript.
    //   3. Fallback: by time, when boundary detection keeps failing, or a section grows too long.
    // The user can also end a section at any time (button or Ctrl+Alt+S).
    public static partial class Summarizer
    {
        public const string SUMMARY_API = "OpenAI";

        // A section shorter than this is merged into the next one instead of being summarized on its own.
        private const int MIN_SECTION_CHARS = 80;
        private const int LOOP_INTERVAL_MS = 2000;
        // How often the open section is checked for a boundary, and how much new speech is needed for a check.
        private static readonly TimeSpan BOUNDARY_CHECK_INTERVAL = TimeSpan.FromSeconds(40);
        private const int MIN_NEW_LINES_FOR_CHECK = 2;
        // After this many failed boundary checks in a row, sections fall back to fixed time.
        private const int MAX_DETECTION_FAILURES = 3;

        private static readonly HttpClient client = new HttpClient()
        {
            Timeout = TimeSpan.FromSeconds(40)
        };
        // For long answers such as the notes draft of a whole class.
        private static readonly HttpClient longClient = new HttpClient()
        {
            Timeout = TimeSpan.FromMinutes(10)
        };

        private static long lastHistoryId = -1;
        // What was not summarized yet of earlier classes when the next one started, as (After, UpTo]: kept for
        // their `FinishLecture`, which may come only after that start.
        private static readonly List<(long After, long UpTo)> leftovers = new();
        // Guards `lastHistoryId` and `leftovers`: a class starts without waiting for `gate`.
        private static readonly object cursorLock = new();
        // Tick and FinishLecture never run at the same time.
        private static readonly SemaphoreSlim gate = new(1, 1);
        private static volatile bool endSectionRequested = false;
        // Last history id of a section that is being closed, or -1. Refinement must not cross it.
        private static long closingThrough = -1;

        internal static bool EndSectionRequested => endSectionRequested;
        internal static long ClosingThrough => Interlocked.Read(ref closingThrough);

        private static DateTime lastBoundaryCheck = DateTime.MinValue;
        private static long lastCheckedHistoryId = 0;
        private static int detectionFailures = 0;

        public static event Action<SectionEntry>? SectionSummarized;
        // What the automatic sections are doing, shown above the summaries on the caption page.
        public static event Action? StatusChanged;
        public static string Status { get; private set; } = string.Empty;

        private static void SetStatus(string status)
        {
            if (Status == status)
                return;
            Status = status;
            StatusChanged?.Invoke();
        }
        public static event Action<int?>? CurrentPageChanged;

        // The slide page the lecturer is currently believed to be on (null if unknown or no slides).
        public static int? CurrentPage { get; private set; }

        [GeneratedRegex(@"\{[\s\S]*\}")]
        private static partial Regex JsonObject();

        static Summarizer()
        {
            SlideDeck.Changed += () =>
            {
                SetCurrentPage(null);
                detectionFailures = 0;
            };
        }

        public static void RequestEndSection()
        {
            endSectionRequested = true;
        }

        // Called after the translation history is cleared, as history ids restart from 1.
        public static void ResetCursor()
        {
            lock (cursorLock)
            {
                lastHistoryId = 0;
                leftovers.Clear();
            }
            lastCheckedHistoryId = 0;
        }

        // A new class starts: sections never reach back into the previous class, and the checks for a change of
        // topic that failed in it do not count against this one.
        public static void StartAt(long firstHistoryId)
        {
            lock (cursorLock)
            {
                if (lastHistoryId >= 0 && firstHistoryId > lastHistoryId)
                    leftovers.Add((lastHistoryId, firstHistoryId));
                lastHistoryId = Math.Max(lastHistoryId, firstHistoryId);
                lastCheckedHistoryId = lastHistoryId;
            }
            lastBoundaryCheck = DateTime.Now;
            detectionFailures = 0;
        }

        // Where the unsummarized part of the class that ends at `lastIdOfLecture` is among `leftovers`; -1 if no
        // class has started since. (Under `cursorLock`.)
        private static int LeftoverOf(long lastIdOfLecture) =>
            leftovers.FindIndex(range => range.After < lastIdOfLecture && lastIdOfLecture <= range.UpTo);

        // The sentences from `firstId` to `lastId` are summarized.
        private static void Advance(long firstId, long lastId)
        {
            lock (cursorLock)
            {
                // Of an earlier class (a new one started while it was summarized).
                int index = leftovers.FindIndex(range => range.After < lastId && firstId <= range.UpTo);
                if (index >= 0)
                    leftovers[index] = (lastId, leftovers[index].UpTo);
                // Not backwards: the cursor may be that of the new class by now.
                lastHistoryId = Math.Max(lastHistoryId, lastId);
            }
        }

        // The class was stopped: summarize what is left of it as its last section, however short.
        // `generation`: of the history when `lastIdOfLecture` was read.
        public static async Task FinishLecture(long lastIdOfLecture, int generation)
        {
            var lecture = Translator.Setting?.Lecture;
            if (lecture == null)
                return;
            await gate.WaitAsync();
            try
            {
                // The history was cleared meanwhile: this class is gone.
                if (generation != SQLiteHistoryLogger.Generation)
                    return;
                long after;
                lock (cursorLock)
                {
                    int index = LeftoverOf(lastIdOfLecture);
                    after = index >= 0 ? leftovers[index].After : lastHistoryId;
                }
                var lines = (await SectionLogger.LoadHistoryRange(after, lastIdOfLecture))
                    .Where(line => !string.IsNullOrWhiteSpace(line.SourceText))
                    .ToList();
                if (lines.Count > 0 && lecture.SummaryEnabled)
                    await CloseSection(lines, CurrentPage, lecture, generation);
                if (generation == SQLiteHistoryLogger.Generation)
                {
                    lock (cursorLock)
                    {
                        // Looked up again: a new class may have started while the summary was written. `After` may
                        // already be `lastIdOfLecture`, moved there by the summary just written.
                        int index = leftovers.FindIndex(
                            range => range.After <= lastIdOfLecture && lastIdOfLecture <= range.UpTo);
                        if (index >= 0)
                            leftovers.RemoveAt(index);
                        else
                            lastHistoryId = Math.Max(lastHistoryId, lastIdOfLecture);
                    }
                }
            }
            finally
            {
                gate.Release();
            }
        }

        public static async Task SummaryLoop()
        {
            // Do not summarize what was logged before this run.
            while (lastHistoryId < 0)
            {
                try
                {
                    lastHistoryId = await SectionLogger.GetMaxHistoryId();
                }
                catch (Exception)
                {
                    await Task.Delay(LOOP_INTERVAL_MS);
                }
            }

            while (true)
            {
                await gate.WaitAsync();
                try
                {
                    await Tick();
                }
                catch (Exception ex)
                {
                    // Never let an error end the loop: it is retried on the next round.
                    try
                    {
                        SetStatus($"总结出错，稍后自动重试：{ex.Message}");
                        SnackbarHost.Show("[ERROR] 小节总结失败。", ex.Message, SnackbarType.Error,
                            timeout: 3, closeButton: true);
                    }
                    catch (Exception)
                    {
                        // Best effort: reporting the error must not end the loop.
                    }
                }
                finally
                {
                    gate.Release();
                }
                // Between classes there is little to do: check less often.
                await Task.Delay(ClassSession.IsRunning || endSectionRequested ? LOOP_INTERVAL_MS : 3 * LOOP_INTERVAL_MS);
            }
        }

        private static async Task Tick()
        {
            var lecture = Translator.Setting?.Lecture;
            if (lecture == null)
                return;

            bool manual = endSectionRequested;
            if (!manual && !lecture.SummaryEnabled)
            {
                SetStatus("自动分节总结已关闭（设置 ③），可以按 Ctrl+Alt+S 手动总结。");
                return;
            }

            int generation = SQLiteHistoryLogger.Generation;
            var lines = (await SectionLogger.LoadHistoryRange(lastHistoryId))
                .Where(line => !string.IsNullOrWhiteSpace(line.SourceText))
                .ToList();

            if (manual)
            {
                endSectionRequested = false;
                if (lines.Count == 0)
                    SnackbarHost.Show("本节还没有新的字幕。", "", SnackbarType.Warning, timeout: 2, closeButton: true);
                else
                    await CloseSection(lines, CurrentPage, lecture, generation);
                return;
            }

            if (lines.Count == 0 || lines.Sum(line => line.SourceText.Length) < MIN_SECTION_CHARS)
            {
                SetStatus(ClassSession.IsRunning ? "等本节内容多一些再总结……" : string.Empty);
                return;
            }

            var elapsed = DateTime.Now - lines[0].Time;
            bool fixedTime = lecture.SegmentMode == SegmentMode.FixedTime ||
                             detectionFailures >= MAX_DETECTION_FAILURES;
            int limit = fixedTime ? lecture.SummaryIntervalMinutes : lecture.MaxSectionMinutes;
            SetStatus($"本节已讲 {(int)elapsed.TotalMinutes} 分钟" +
                      (fixedTime ? $"，满 {limit} 分钟自动总结" : $"，换话题时总结，最晚 {limit} 分钟") +
                      (detectionFailures > 0 ? $"（话题判断失败 {detectionFailures} 次）" : string.Empty));

            if (fixedTime)
            {
                if (elapsed >= TimeSpan.FromMinutes(lecture.SummaryIntervalMinutes))
                    await CloseSection(lines, CurrentPage, lecture, generation);
                // Retry the detection from time to time.
                if (detectionFailures >= MAX_DETECTION_FAILURES && DateTime.Now - lastBoundaryCheck > TimeSpan.FromMinutes(5))
                    detectionFailures = MAX_DETECTION_FAILURES - 1;
                return;
            }

            // Too long without a detected boundary: close it anyway.
            if (elapsed >= TimeSpan.FromMinutes(lecture.MaxSectionMinutes))
            {
                await CloseSection(lines, CurrentPage, lecture, generation);
                return;
            }

            int newLines = lines.Count(line => line.Id > lastCheckedHistoryId);
            if (DateTime.Now - lastBoundaryCheck < BOUNDARY_CHECK_INTERVAL || newLines < MIN_NEW_LINES_FOR_CHECK)
                return;

            lastBoundaryCheck = DateTime.Now;
            lastCheckedHistoryId = lines[^1].Id;

            Boundary boundary;
            SetStatus("正在判断老师是否换了话题……");
            try
            {
                boundary = await DetectBoundary(lines);
                detectionFailures = 0;
            }
            catch (Exception ex)
            {
                detectionFailures++;
                if (detectionFailures >= MAX_DETECTION_FAILURES)
                    SnackbarHost.Show("[WARNING] 无法自动识别分段，暂时改为按时间分节。", ex.Message,
                        SnackbarType.Warning, timeout: 3, closeButton: true);
                return;
            }

            if (boundary.LastLineOfFinishedSection is int last && last >= 1)
            {
                last = Math.Min(last, lines.Count);
                var finished = lines.Take(last).ToList();
                // Too little to stand on its own: keep it with the next section.
                if (finished.Sum(line => line.SourceText.Length) >= MIN_SECTION_CHARS)
                    await CloseSection(finished, boundary.FinishedPage ?? CurrentPage, lecture, generation);
            }
            if (boundary.CurrentPage != null && SlideDeck.GetPage(boundary.CurrentPage) != null)
                SetCurrentPage(boundary.CurrentPage);
        }

        private static void SetCurrentPage(int? page)
        {
            if (CurrentPage == page)
                return;
            CurrentPage = page;
            CurrentPageChanged?.Invoke(page);
        }

        private record Boundary(int? LastLineOfFinishedSection, int? FinishedPage, int? CurrentPage);

        private static async Task<Boundary> DetectBoundary(List<HistoryLine> lines)
        {
            var system = new StringBuilder();
            system.AppendLine(
                "You segment the live transcript of a lecture into sections. " +
                "The transcript comes from speech recognition and may contain errors. " +
                "The lines below are the current open section, numbered from 1.");
            if (SlideDeck.IsLoaded)
            {
                system.AppendLine(
                    "The lecturer is presenting the slides listed below. A section corresponds to one slide page " +
                    "(or one bullet point when a page is discussed for a long time). " +
                    "Decide which page the lecturer is on, and whether they moved to another page within these lines.");
                system.AppendLine(CurrentPage == null
                    ? "The current page is unknown."
                    : $"Before these lines, the lecturer was believed to be on page {CurrentPage}.");
                system.AppendLine("Slides:");
                system.AppendLine(SlideDeck.Outline(CurrentPage));
            }
            else
            {
                system.AppendLine(
                    "Decide whether the lecturer clearly moved on to a new topic or point within these lines. " +
                    "Do not split on small digressions, examples or questions about the same topic.");
            }
            system.AppendLine(
                "Reply with a json object only: " +
                "{\"boundary\": <number of the LAST line of the finished section, or null if all lines are still the same section>, " +
                "\"finished_page\": <page number of the finished section, or null>, " +
                "\"current_page\": <page number the lecturer is on at the last line, or null>}. " +
                "Page numbers must be null when there are no slides.");

            var transcript = new StringBuilder();
            for (int i = 0; i < lines.Count; i++)
                transcript.AppendLine($"{i + 1}. {lines[i].SourceText}");

            string output = await Chat(system.ToString(), transcript.ToString(), maxTokens: 200, temperature: 0, json: true, lowEffort: true);
            var match = JsonObject().Match(output);
            if (!match.Success)
                throw new FormatException($"Unexpected reply: {output}");

            using var doc = JsonDocument.Parse(match.Value);
            int? Read(string name) =>
                doc.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
                    ? value.GetInt32() : null;
            return new Boundary(Read("boundary"), Read("finished_page"), Read("current_page"));
        }

        // `generation`: of the history when `lines` were read.
        private static async Task CloseSection(List<HistoryLine> lines, int? page, LectureState lecture, int generation)
        {
            Interlocked.Exchange(ref closingThrough, lines[^1].Id);
            try
            {
                SetStatus("正在总结本节……");
                string summary;
                try
                {
                    summary = await Summarize(lines, page, lecture);
                }
                catch (Exception ex)
                {
                    summary = $"[Summary failed] {ex.Message}";
                }

                // The history was cleared while the summary was written: its sentences are gone, and their ids will be
                // used again.
                if (generation != SQLiteHistoryLogger.Generation)
                {
                    SetStatus(string.Empty);
                    return;
                }

                var section = await SectionLogger.AddSection(
                    lines[0].Time, lines[^1].Time, lines[0].Id, lines[^1].Id, summary, page);
                Advance(lines[0].Id, lines[^1].Id);
                lastBoundaryCheck = DateTime.Now;

                SectionSummarized?.Invoke(section);
                SetStatus(string.Empty);
                if (!summary.StartsWith("[Summary failed]"))
                    Speaker.EnqueueSummary(summary);
                else
                    SnackbarHost.Show("[ERROR] 小节总结失败。", summary, SnackbarType.Error,
                        timeout: 3, closeButton: true);
            }
            finally
            {
                Interlocked.CompareExchange(ref closingThrough, -1, lines[^1].Id);
            }
        }

        private static async Task<string> Summarize(List<HistoryLine> lines, int? page, LectureState lecture)
        {
            string language = LectureState.OutputLanguage();
            string system = string.Format(lecture.SummaryPrompt, language) + LectureState.NATURAL_NOTES_HINT +
                            LectureState.OriginalOnlyHint() +
                            LectureState.SubjectHint();
            var slide = SlideDeck.GetPage(page);
            if (slide != null)
                system += $"\n\nThis section corresponds to slide page {slide.Number}: {slide.Text}";

            var transcript = new StringBuilder();
            foreach (var line in lines)
                transcript.AppendLine($"[{line.Time:HH:mm:ss}] {line.SourceText}");

            return await Chat(system, transcript.ToString(), maxTokens: 600, temperature: 0.3);
        }

        // Probe translation-only configurations with a translation request.
        public static async Task<string> TestConnection(OpenAIConfig? selectedConfig = null)
        {
            var config = selectedConfig ?? Config;
            if (config == null || string.IsNullOrWhiteSpace(config.ApiUrl))
                throw new InvalidOperationException("请先填好接口地址、密钥和模型。");

            if (IsTranslateOnly(config))
            {
                string translated = await TranslateProbe(config);
                return $"✓ 连接正常（{Describe(config)}）：“Good morning.” → {translated}\n⚠ {TRANSLATE_ONLY_HINT}";
            }

            string reply = await Chat("Reply with the single word OK.", "ping", maxTokens: 16, temperature: 0, lowEffort: true,
                selectedConfig: config);
            return $"✓ 连接正常（{Describe(config)}），模型回复：{reply}";
        }

        // Translation-only protocol: one user message plus translation_options.
        private static async Task<string> TranslateProbe(OpenAIConfig config)
        {
            var requestData = new Dictionary<string, object>
            {
                ["model"] = config.ModelName,
                ["messages"] = new List<BaseLLMConfig.Message>
                {
                    new BaseLLMConfig.Message { role = "user", content = "Good morning." }
                },
                ["translation_options"] = new
                {
                    source_lang = TranslateAPI.QwenMTSourceLanguage(),
                    target_lang = "Chinese"
                }
            };

            using var response = await Post(config, requestData);
            string body = await response.Content.ReadAsStringAsync();
            if (response.StatusCode == System.Net.HttpStatusCode.PaymentRequired)
                throw new HttpRequestException(
                    TextUtil.PaymentRequiredMessage(TextUtil.HostOf(config.ApiUrl), body), null, response.StatusCode);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException(
                    $"HTTP {(int)response.StatusCode} {response.StatusCode}" + TextUtil.ProviderError(body, config.ApiUrl),
                    null, response.StatusCode);

            var responseObj = JsonSerializer.Deserialize<OpenAIConfig.Response>(body);
            string output = responseObj?.choices?.FirstOrDefault()?.message?.content?.Trim() ?? string.Empty;
            return string.IsNullOrEmpty(output) ? "（空回复）" : output;
        }

        // Summaries may use a different slot from translation-only configurations.
        public static OpenAIConfig? Config
        {
            get
            {
                var setting = Translator.Setting;
                if (setting == null)
                    return null;
                return setting.GetOpenAIConfig(setting.Lecture?.SummaryConfigName)
                       ?? setting[SUMMARY_API] as OpenAIConfig;
            }
        }

        internal static bool CanChat => !IsTranslateOnly(Config);

        private static bool IsTranslateOnly(OpenAIConfig? config) =>
            config?.IsQwenMT == true;

        private static string Describe(OpenAIConfig config)
        {
            string model = string.IsNullOrWhiteSpace(config.ModelName) ? "未填模型" : config.ModelName;
            return string.IsNullOrWhiteSpace(config.ConfigName) ? model : $"{config.ConfigName} / {model}";
        }

        private const string TRANSLATE_ONLY_HINT =
            "此配置使用翻译专用协议，不能做小节总结。请为摘要选择支持对话的模型配置。";

        internal static async Task<string> Chat(string system, string user, int maxTokens, double temperature,
            bool json = false, bool longRequest = false, bool lowEffort = false, OpenAIConfig? selectedConfig = null)
        {
            var config = selectedConfig ?? Config;
            if (config == null || string.IsNullOrWhiteSpace(config.ApiUrl))
                throw new InvalidOperationException(
                    "请先在 API 设置的 \"OpenAI\" 一项里填好接口地址、密钥和模型（例如 DeepSeek）。");
            if (IsTranslateOnly(config))
                throw new InvalidOperationException($"小节总结模型「{Describe(config)}」不可用：{TRANSLATE_ONLY_HINT}");

            if (ApiProviders.IsClaude(config.ApiUrl))
            {
                if (string.IsNullOrWhiteSpace(config.ApiKey))
                    throw new InvalidOperationException("还没有填 Claude 的 API Key，请到“设置”页的“模型与 API”里填写。");
                return await ClaudeApi.Complete(config, system, [("user", user)], maxTokens,
                    longRequest ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(40),
                    lowEffort ? Effort.Low : Effort.Medium);
            }

            bool gemini = ApiProviders.IsGemini(config.ApiUrl);
            var requestData = new Dictionary<string, object>
            {
                ["model"] = config.ModelName,
                ["messages"] = new List<BaseLLMConfig.Message>
                {
                    new BaseLLMConfig.Message { role = "system", content = system },
                    new BaseLLMConfig.Message { role = "user", content = user }
                },
                ["temperature"] = temperature,
                // Gemini 3 always thinks, and the thinking may count toward the output limit.
                ["max_tokens"] = gemini ? maxTokens + 2048 : maxTokens,
                ["stream"] = false,
            };
            if (gemini)
                requestData["reasoning_effort"] = lowEffort ? "minimal" : "low";
            if (json)
                requestData["response_format"] = new { type = "json_object" };

            var response = await Post(config, requestData, longRequest);
            // Some OpenAI-compatible servers do not support `response_format`.
            // (not for Arrearage: that is the account, and the second request would fail the same way).
            if (json && (int)response.StatusCode is 400 or 422 &&
                !TextUtil.IsArrears(await response.Content.ReadAsStringAsync()))
            {
                response.Dispose();
                requestData.Remove("response_format");
                response = await Post(config, requestData, longRequest);
            }

            using (response)
            {
                string responseString = await response.Content.ReadAsStringAsync();
                if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                    throw new HttpRequestException("API Key 无效（HTTP 401），请重新粘贴 API Key。");
                if (response.StatusCode == System.Net.HttpStatusCode.Forbidden &&
                    TextUtil.IsQuotaExhausted(responseString))
                    throw new HttpRequestException(TextUtil.QuotaExhaustedMessage, null, response.StatusCode);
                if (response.StatusCode == System.Net.HttpStatusCode.BadRequest && TextUtil.IsArrears(responseString))
                    throw new HttpRequestException(TextUtil.ArrearageMessage, null, response.StatusCode);
                if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                    throw new HttpRequestException(TextUtil.RateLimitMessage, null, response.StatusCode);
                if (response.StatusCode == System.Net.HttpStatusCode.PaymentRequired)
                    throw new HttpRequestException(
                        TextUtil.PaymentRequiredMessage(TextUtil.HostOf(config.ApiUrl), responseString), null, response.StatusCode);
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException(
                        $"HTTP Error - {(int)response.StatusCode} {response.StatusCode}" +
                        TextUtil.ProviderError(responseString, config.ApiUrl), null, response.StatusCode);

                var responseObj = JsonSerializer.Deserialize<OpenAIConfig.Response>(responseString);
                string output = responseObj?.choices?.FirstOrDefault()?.message?.content ?? string.Empty;
                output = RegexPatterns.ModelThinking().Replace(output, string.Empty).Trim();
                if (string.IsNullOrEmpty(output))
                    throw new InvalidOperationException("模型返回了空内容。");
                return output;
            }
        }

        private static async Task<HttpResponseMessage> Post(OpenAIConfig config, Dictionary<string, object> requestData,
            bool longRequest = false)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, TextUtil.NormalizeUrl(config.ApiUrl));
            request.Headers.Add("Authorization", $"Bearer {config.ApiKey.Trim()}");
            request.Content = new StringContent(JsonSerializer.Serialize(requestData), Encoding.UTF8, "application/json");
            return await (longRequest ? longClient : client).SendAsync(request);
        }
    }
}
