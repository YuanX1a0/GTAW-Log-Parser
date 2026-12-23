using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace Assistant.Controllers
{
    /// <summary>
    /// Translates text using the free Google Translate endpoint
    /// or a DeepSeek (OpenAI-compatible) chat model.
    /// </summary>
    public static class TranslationController
    {
        /// <summary>
        /// A selectable free Google Translate mirror source.
        /// </summary>
        public sealed class GoogleTranslateSource
        {
            public string Id;
            public string Url;

            public GoogleTranslateSource(string id, string url)
            {
                Id = id;
                Url = url;
            }
        }

        /// <summary>
        /// The free Google Translate mirror endpoints. Different hosts and
        /// client tokens have independent rate limits, so the player can pick
        /// one or let the app try them all ("auto").
        /// </summary>
        public static readonly GoogleTranslateSource[] GoogleTranslateSources = new[]
        {
            new GoogleTranslateSource("gtx", "https://translate.googleapis.com/translate_a/single?client=gtx&sl={0}&tl={1}&dt=t&q={2}"),
            new GoogleTranslateSource("at", "https://translate.googleapis.com/translate_a/single?client=at&sl={0}&tl={1}&dt=t&q={2}"),
            new GoogleTranslateSource("legacy", "https://translate.googleapis.com/translate_a/t?client=gtx&sl={0}&tl={1}&dt=t&q={2}"),
            new GoogleTranslateSource("com", "https://translate.google.com/translate_a/single?client=gtx&sl={0}&tl={1}&dt=t&q={2}"),
            new GoogleTranslateSource("cn", "https://translate.google.cn/translate_a/single?client=gtx&sl={0}&tl={1}&dt=t&q={2}"),
        };
        private const string DeepSeekChatUrl = "https://api.deepseek.com/v1/chat/completions";
        private const string DeepLFreeApiUrl = "https://api-free.deepl.com/v2/translate";
        private const string DeepLProApiUrl = "https://api.deepl.com/v2/translate";
        private const string DoubaoChatUrl = "https://ark.cn-beijing.volces.com/api/v3/chat/completions";
        private const string ZoomTranslatorUrl = "https://api.zoom.us/v2/aiservices/translator/translate";
        public const string IndexTranslateEndpoint = "https://index-translate.bilibili.com/v1";
        public const string IndexDefaultModel = "Index-Translate-35B-A3B";

        /// <summary>Text models of the Bilibili Index-Translate service shown initially.</summary>
        public static readonly string[] IndexDefaultModels = new[]
        {
            "Index-Translate-35B-A3B",
            "Index-Translate-9B",
            "Index-Translate-2B",
            "Index-Nailong-9B",
            "Index-Nailong-2B",
            "Index-Homura-9B",
            "Index-Homura-2B"
        };

        static TranslationController()
        {
            // Force TLS 1.2 (required by DeepSeek / DeepL; without it every request
            // falls back through old protocols and stalls several seconds).
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            // Allow more concurrent connections per host so the parallel translation
            // workers are not serialised on the default limit of 2.
            ServicePointManager.DefaultConnectionLimit = 8;
            // Load the on-disk translation cache so repeated chat lines (e.g. "on my
            // way") are answered from disk instead of burning API quota again.
            try
            {
                if (File.Exists(CacheFilePath))
                {
                    string json = File.ReadAllText(CacheFilePath, Encoding.UTF8);
                    Dictionary<string, string> saved = new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(json);
                    if (saved != null)
                    {
                        lock (CacheLock)
                        {
                            foreach (KeyValuePair<string, string> entry in saved)
                            {
                                if (TranslationCache.Count >= MaxCacheEntries)
                                    break;
                                TranslationCache[entry.Key] = entry.Value;
                            }
                        }
                    }
                }
            }
            catch { /* corrupt or missing cache file is not fatal */ }
            CacheFlushTimer = new Timer(FlushCacheTimerCallback, null, 3000, 3000);
        }

        private static void FlushCacheTimerCallback(object state)
        {
            try
            {
                lock (CacheSaveLock)
                {
                    if (!cacheDirty)
                        return;
                    cacheDirty = false;
                }
                Dictionary<string, string> snapshot;
                lock (CacheLock)
                {
                    snapshot = new Dictionary<string, string>(TranslationCache);
                }
                Directory.CreateDirectory(CacheFileDirectory);
                string json = new JavaScriptSerializer().Serialize(snapshot);
                File.WriteAllText(CacheFilePath, json, new UTF8Encoding(false));
            }
            catch { /* never let cache persistence break translation */ }
        }

        /// <summary>
        /// Flushes any pending cached translations to disk immediately.
        /// Called on application shutdown so nothing is lost.
        /// </summary>
        public static void FlushCache()
        {
            lock (CacheSaveLock)
            {
                cacheDirty = true;
            }
            FlushCacheTimerCallback(null);
        }

        private static readonly Regex ProtectedPattern = new Regex(@"\[\d{1,2}:\d{2}(?::\d{2})?\]|https?://\S+|[()\[\]]");

        /// <summary>
        /// Proper nouns / special terms that must never be translated:
        /// common GTAW / RP abbreviations, organisations and locations.
        /// Matched case-insensitively and restored exactly as written.
        /// </summary>
        private static readonly string[] SpecialNouns =
        {
            "Los Santos", "San Andreas", "Blaine County", "Paleto Bay", "Sandy Shores",
            "Grove Street", "Vinewood", "Del Perro", "Vespucci", "Cypress Flats",
            "Grapeseed", "Chumash", "Harmony", "Mount Chiliad", "Fort Zancudo",
            "OOC", "IC", "RP", "RDM", "VDM", "AFK", "BRB", "LFG", "LFM",
            "EMS", "SASP", "LSPD", "LSSD", "SAHP", "DOJ", "DOC", "SADOC", "SAJD",
            "LEO", "FBI", "PD", "SD", "SAGOV", "GTAW"
        };

        private static readonly object CacheLock = new object();
        private static readonly Dictionary<string, string> TranslationCache = new Dictionary<string, string>(StringComparer.Ordinal);
        private const int MaxCacheEntries = 50000;
        private static readonly string CacheFileDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GTAW-Log-Parser");
        private static readonly string CacheFilePath = Path.Combine(CacheFileDirectory, "translation-cache.json");
        public static readonly string ErrorLogPath = Path.Combine(CacheFileDirectory, "translation-errors.log");
        public static readonly string AppLogPath = Path.Combine(CacheFileDirectory, "app.log");
        private static readonly object CacheSaveLock = new object();
        private static bool cacheDirty;
        private static readonly Timer CacheFlushTimer;

        // Rate-limit (HTTP 429) cooldown: once the provider keeps answering
        // 429 the app pauses translation for a while instead of hammering it.
        private static readonly object RateLimitLock = new object();
        private static DateTime rateLimitCooldownUntil = DateTime.MinValue;
        private static DateTime lastRateLimitLogAt = DateTime.MinValue;
        private static readonly TimeSpan RateLimitCooldown = TimeSpan.FromSeconds(120);

        // Recent chat history used as context for AI translations. The chat
        // capture feeds the raw message lines here; when "AI context
        // translation" is enabled the recent lines are injected into the AI
        // system prompt so the model understands what was said before.
        private static readonly object ContextLock = new object();
        private static readonly List<string> ChatContextLines = new List<string>();
        private const int MaxChatContextLineLength = 1000;
        // Enough raw history to fill the largest supported budget (256K
        // tokens) even when the chat lines are short.
        private const int MaxBufferedChatContextLines = 20000;
        public const int DefaultChatContextTokens = 4096;
        public const int MinChatContextTokens = 256;
        public const int MaxChatContextTokens = 262144;

        /// <summary>
        /// Token budget for the recent chat history fed to the model when AI
        /// context translation is on. Configurable from 256 up to 262144
        /// (the 256K window of models such as Index-Nailong).
        /// </summary>
        public static int ChatContextTokenLimit
        {
            get
            {
                int tokens = Assistant.Properties.Settings.Default.AIContextTokens;
                if (tokens < MinChatContextTokens)
                    tokens = DefaultChatContextTokens;
                if (tokens > MaxChatContextTokens)
                    tokens = MaxChatContextTokens;
                return tokens;
            }
        }

        /// <summary>Per-model context-window metadata reported by /models.</summary>
        public sealed class ModelContextInfo
        {
            public int ContextLength;
            public int MaxInputTokens;
            public int MaxOutputTokens;
        }

        private static readonly Dictionary<string, ModelContextInfo> ModelContextInfos =
            new Dictionary<string, ModelContextInfo>(StringComparer.OrdinalIgnoreCase);
        private static readonly object ModelContextLock = new object();

        private static int ReadModelIntField(Dictionary<string, object> item, string key)
        {
            object value;
            if (!item.TryGetValue(key, out value) || value == null)
                return 0;
            if (value is int)
                return (int)value;
            if (value is long)
            {
                long l = (long)value;
                return l > int.MaxValue ? int.MaxValue : (l < 0 ? 0 : (int)l);
            }
            if (value is double)
            {
                double d = (double)value;
                return d > int.MaxValue ? int.MaxValue : (d < 0 ? 0 : (int)d);
            }
            int parsed;
            return int.TryParse(value.ToString(), out parsed) ? parsed : 0;
        }

        private static void RecordModelContextInfo(Dictionary<string, object> item, string modelId)
        {
            ModelContextInfo info = new ModelContextInfo
            {
                ContextLength = ReadModelIntField(item, "context_length"),
                MaxInputTokens = ReadModelIntField(item, "max_input_tokens"),
                MaxOutputTokens = ReadModelIntField(item, "max_output_tokens")
            };
            if (info.ContextLength <= 0 && info.MaxInputTokens <= 0 && info.MaxOutputTokens <= 0)
                return;
            lock (ModelContextLock)
                ModelContextInfos[modelId] = info;
        }

        /// <summary>Context window (input+output tokens) for a model, 0 if unknown.</summary>
        public static int GetModelContextTokenLimit(string model)
        {
            if (string.IsNullOrWhiteSpace(model))
                return 0;
            lock (ModelContextLock)
            {
                ModelContextInfo info;
                return ModelContextInfos.TryGetValue(model, out info) ? info.ContextLength : 0;
            }
        }

        /// <summary>Maximum input tokens (context minus output) for a model, 0 if unknown.</summary>
        public static int GetModelInputTokenLimit(string model)
        {
            if (string.IsNullOrWhiteSpace(model))
                return 0;
            lock (ModelContextLock)
            {
                ModelContextInfo info;
                if (!ModelContextInfos.TryGetValue(model, out info))
                    return 0;
                return info.MaxInputTokens > 0 ? info.MaxInputTokens : info.ContextLength;
            }
        }

        /// <summary>
        /// Rough token estimate for mixed Chinese/English chat text: one token
        /// per CJK character and one per four other characters.
        /// </summary>
        private static int EstimateTokens(string text)
        {
            if (string.IsNullOrEmpty(text))
                return 0;
            int cjk = 0;
            for (int i = 0; i < text.Length; ++i)
            {
                char c = text[i];
                if ((c >= 0x2E80 && c <= 0x9FFF) || (c >= 0xF900 && c <= 0xFAFF) || (c >= 0xFF00 && c <= 0xFFEF))
                    ++cjk;
            }
            int other = text.Length - cjk;
            return cjk + (other + 3) / 4;
        }

        /// <summary>
        /// Token budget actually used for history. Never exceeds the selected
        /// model's advertised max_input_tokens (leaving room for the prompt).
        /// </summary>
        private static int GetChatContextBudget(string model)
        {
            int budget = ChatContextTokenLimit;
            int inputLimit = GetModelInputTokenLimit(model);
            if (inputLimit > 0)
            {
                int safe = inputLimit - 1024;
                if (safe < MinChatContextTokens)
                    safe = inputLimit;
                if (budget > safe)
                    budget = safe;
            }
            return budget;
        }

        /// <summary>
        /// Whether AI context translation is currently enabled in the settings.
        /// The chat capture checks this before feeding raw lines to the buffer.
        /// </summary>
        public static bool ChatContextEnabled
        {
            get { return Assistant.Properties.Settings.Default.EnableAIContextTranslation; }
        }

        /// <summary>
        /// Adds one raw chat line to the recent-chat context buffer (used only
        /// when AI context translation is enabled). Old lines are trimmed.
        /// </summary>
        public static void PushChatContext(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return;
            string line = text.Trim();
            if (line.Length > MaxChatContextLineLength)
                line = line.Substring(0, MaxChatContextLineLength);
            lock (ContextLock)
            {
                ChatContextLines.Add(line);
                // Keep enough raw history for the largest context budget.
                while (ChatContextLines.Count > MaxBufferedChatContextLines)
                    ChatContextLines.RemoveAt(0);
            }
        }

        /// <summary>
        /// Empties the recent-chat context buffer.
        /// </summary>
        public static void ClearChatContext()
        {
            lock (ContextLock)
                ChatContextLines.Clear();
        }

        /// <summary>
        /// Returns the most recent chat lines that fit inside the token budget
        /// (newest-first selection, returned in chronological order).
        /// </summary>
        private static List<string> SelectChatContextLines(string model)
        {
            List<string> selected = new List<string>();
            int budget = GetChatContextBudget(model);
            int used = 0;
            lock (ContextLock)
            {
                for (int i = ChatContextLines.Count - 1; i >= 0; --i)
                {
                    string line = ChatContextLines[i];
                    int tokens = EstimateTokens(line) + 1; // newline
                    if (selected.Count > 0 && used + tokens > budget)
                        break;
                    selected.Add(line);
                    used += tokens;
                    if (used >= budget)
                        break;
                }
            }
            selected.Reverse();
            return selected;
        }

        /// <summary>
        /// Returns a prompt fragment describing the recent chat history, or
        /// null when AI context translation is disabled or no history exists.
        /// The fragment tells the model to only use the history as context and
        /// never translate or repeat it.
        /// </summary>
        private static string BuildChatContextFragment(string model)
        {
            if (!Assistant.Properties.Settings.Default.EnableAIContextTranslation)
                return null;
            List<string> lines = SelectChatContextLines(model);
            if (lines.Count == 0)
                return null;
            return "\nRecent chat history for context (do NOT translate or repeat it, use it only to understand the current message):\n<history>\n"
                + string.Join("\n", lines) + "\n</history>";
        }

        /// <summary>
        /// Appends the recent chat history to the AI system prompt when the
        /// setting is on. Returns the prompt unchanged otherwise.
        /// </summary>
        private static string AppendChatContext(string systemPrompt, string model)
        {
            string fragment = BuildChatContextFragment(model);
            return fragment == null ? systemPrompt : systemPrompt + fragment;
        }

        /// <summary>
        /// Short hash of the exact history that will be sent, for the cache
        /// key. Hashing keeps cache keys small even with a 256K-token history.
        /// </summary>
        private static string BuildChatContextSignature(string model)
        {
            List<string> lines = SelectChatContextLines(model);
            if (lines.Count == 0)
                return string.Empty;
            string joined = string.Join("\n", lines);
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(joined));
                StringBuilder sb = new StringBuilder(32);
                for (int i = 0; i < 16; ++i)
                    sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        /// <summary>
        /// Whether the provider is currently inside the 429 cooldown window.
        /// </summary>
        public static bool IsInRateLimitCooldown()
        {
            lock (RateLimitLock)
                return DateTime.Now < rateLimitCooldownUntil;
        }

        /// <summary>
        /// Starts (or extends) the 429 cooldown so subsequent translation
        /// attempts fail fast without burning more requests.
        /// </summary>
        private static void EnterRateLimitCooldown()
        {
            lock (RateLimitLock)
                rateLimitCooldownUntil = DateTime.Now.Add(RateLimitCooldown);
        }

        /// <summary>
        /// Clears the 429 cooldown (used after a successful request).
        /// </summary>
        private static void ClearRateLimitCooldown()
        {
            lock (RateLimitLock)
                rateLimitCooldownUntil = DateTime.MinValue;
        }

        private static int _cacheHits;
        private static int _fuzzyCacheHits;

        /// <summary>
        /// Number of cache hits since the process started.
        /// </summary>
        public static int CacheHits
        {
            get
            {
                lock (CacheLock)
                    return _cacheHits;
            }
        }

        /// <summary>
        /// Number of fuzzy (approximate) cache hits since the process started.
        /// Fuzzy hits are also included in <see cref="CacheHits"/>.
        /// </summary>
        public static int FuzzyCacheHits
        {
            get
            {
                lock (CacheLock)
                    return _fuzzyCacheHits;
            }
        }

        /// <summary>
        /// Appends a general event line (timestamped, categorised) to the
        /// application log that feeds the realtime log page. Never throws.
        /// </summary>
        public static void LogEvent(string category, string message)
        {
            try
            {
                Directory.CreateDirectory(CacheFileDirectory);
                TrimLogIfNeeded();
                string line = string.Format("{0:HH:mm:ss} [{1}] {2}{3}", DateTime.Now, category, message, Environment.NewLine);
                File.AppendAllText(AppLogPath, line, Encoding.UTF8);
            }
            catch { /* never let logging break the app */ }
        }

        /// <summary>
        /// Keeps app.log from growing without bound: once it exceeds 5 MB it is
        /// truncated to the newest 1 MB so the realtime log page stays fast.
        /// </summary>
        private static void TrimLogIfNeeded()
        {
            const long maxBytes = 5 * 1024 * 1024;
            const long keepBytes = 1 * 1024 * 1024;
            FileInfo info = new FileInfo(AppLogPath);
            if (!info.Exists || info.Length <= maxBytes)
                return;
            byte[] tail = new byte[keepBytes];
            using (FileStream stream = new FileStream(AppLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                stream.Seek(-keepBytes, SeekOrigin.End);
                stream.Read(tail, 0, tail.Length);
            }
            File.WriteAllBytes(AppLogPath, tail);
        }

        /// <summary>
        /// Truncates a string for log lines, collapsing newlines.
        /// </summary>
        public static string Short(string s)
        {
            s = (s ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
            if (s.Length <= 40)
                return s;
            return s.Substring(0, 40) + "...";
        }

        /// <summary>
        /// Appends a translation failure reason to the on-disk error log so the
        /// user (or support) can see why a chat line stayed in the original
        /// language instead of showing a translation.
        /// During a rate-limit cooldown the repeated 429 errors are throttled
        /// to one line every 30 seconds instead of spamming the log.
        /// </summary>
        public static void LogTranslationError(string provider, string message)
        {
            try
            {
                lock (RateLimitLock)
                {
                    if (DateTime.Now < rateLimitCooldownUntil)
                    {
                        if ((DateTime.Now - lastRateLimitLogAt).TotalSeconds < 30)
                            return;
                        lastRateLimitLogAt = DateTime.Now;
                        int remaining = (int)Math.Ceiling((rateLimitCooldownUntil - DateTime.Now).TotalSeconds);
                        message += "（限流冷却中，约 " + remaining + " 秒后自动恢复）";
                    }
                }
                Directory.CreateDirectory(CacheFileDirectory);
                string line = string.Format("{0:HH:mm:ss} [{1}] {2}{3}", DateTime.Now, provider ?? "?", message, Environment.NewLine);
                File.AppendAllText(ErrorLogPath, line, Encoding.UTF8);
                LogEvent("error", (provider ?? "?") + " " + message);
            }
            catch { /* never let logging break translation */ }
        }

        /// <summary>
        /// Number of entries currently held in the translation cache.
        /// </summary>
        public static int CacheCount
        {
            get
            {
                lock (CacheLock)
                    return TranslationCache.Count;
            }
        }

        /// <summary>
        /// Size of the on-disk translation cache file in bytes.
        /// </summary>
        public static long CacheSizeBytes
        {
            get
            {
                try
                {
                    return File.Exists(CacheFilePath) ? new FileInfo(CacheFilePath).Length : 0;
                }
                catch
                {
                    return 0;
                }
            }
        }

        /// <summary>
        /// Returns the most recently cached translations (newest first), limited
        /// to <paramref name="limit"/> entries.
        /// </summary>
        public static List<TranslationCacheEntry> GetRecentCacheEntries(int limit)
        {
            List<TranslationCacheEntry> result = new List<TranslationCacheEntry>();
            lock (CacheLock)
            {
                int skip = Math.Max(0, TranslationCache.Count - limit);
                int index = 0;
                foreach (KeyValuePair<string, string> pair in TranslationCache)
                {
                    if (index++ < skip)
                        continue;

                    int lastSeparator = pair.Key.LastIndexOf('|');
                    string source = lastSeparator >= 0 && lastSeparator < pair.Key.Length - 1
                        ? pair.Key.Substring(lastSeparator + 1)
                        : pair.Key;
                    result.Add(new TranslationCacheEntry { Source = source, Translation = pair.Value });
                    if (result.Count >= limit)
                        break;
                }
            }
            result.Reverse();
            return result;
        }

        /// <summary>
        /// Removes every cached translation from memory and disk.
        /// </summary>
        public static void ClearCache()
        {
            lock (CacheLock)
            {
                TranslationCache.Clear();
            }
            lock (CacheSaveLock)
            {
                cacheDirty = true;
            }
            FlushCacheTimerCallback(null);
        }

        private static string GetCachedTranslation(string key)
        {
            lock (CacheLock)
            {
                string value;
                return TranslationCache.TryGetValue(key, out value) ? value : null;
            }
        }

        /// <summary>
        /// Normalizes translation text for cache keying so that cosmetic
        /// differences (extra whitespace, case, trailing punctuation,
        /// full-width characters) reuse the same cached translation.
        /// CJK text is only trimmed and whitespace-collapsed.
        /// </summary>
        public static string NormalizeCacheKey(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            // Collapse runs of whitespace into single spaces and trim.
            StringBuilder sb = new StringBuilder(text.Length);
            bool hasCjk = false;
            bool pendingSpace = false;
            foreach (char c in text)
            {
                if (char.IsWhiteSpace(c))
                {
                    if (sb.Length > 0)
                        pendingSpace = true;
                    continue;
                }
                if (pendingSpace)
                {
                    sb.Append(' ');
                    pendingSpace = false;
                }
                if (c >= 0x4E00 && c <= 0x9FFF)
                    hasCjk = true;
                sb.Append(c);
            }
            if (sb.Length == 0)
                return string.Empty;

            if (hasCjk)
                return sb.ToString();

            // Non-CJK text: lowercase and convert full-width to half-width.
            StringBuilder norm = new StringBuilder(sb.Length);
            for (int i = 0; i < sb.Length; i++)
            {
                char c = sb[i];
                if (c >= 0xFF01 && c <= 0xFF5E)
                    c = (char)(c - 0xFEE0);
                norm.Append(char.ToLowerInvariant(c));
            }

            // Strip trailing sentence punctuation so "on my way." / "on my way!"
            // map to the same key.
            return norm.ToString().TrimEnd('.', '!', '?', '。', '！', '？');
        }

        /// <summary>
        /// Dice coefficient over character bigrams (0..1), used for fuzzy
        /// cache matching. No string allocations; pairs are hashed as ints.
        /// </summary>
        private static double DiceCoefficient(string a, string b)
        {
            int na = a.Length - 1;
            int nb = b.Length - 1;
            if (na < 1 || nb < 1)
                return string.Equals(a, b, StringComparison.Ordinal) ? 1.0 : 0.0;
            HashSet<int> bigrams = new HashSet<int>();
            for (int i = 0; i < na; i++)
                bigrams.Add((a[i] << 16) | a[i + 1]);
            int intersection = 0;
            for (int i = 0; i < nb; i++)
            {
                if (bigrams.Contains((b[i] << 16) | b[i + 1]))
                    intersection++;
            }
            return (2.0 * intersection) / (na + nb);
        }

        /// <summary>
        /// Extracts the sequence of numbers (in order) from a string.
        /// Used to prevent fuzzy cache hits when key information such as
        /// quantities ("3 crates" vs "4 crates") differs between messages.
        /// </summary>
        private static readonly Regex NumberRegex = new Regex(@"\d+", RegexOptions.Compiled);

        private static List<string> ExtractNumbers(string text)
        {
            List<string> numbers = new List<string>();
            foreach (Match m in NumberRegex.Matches(text))
                numbers.Add(m.Value);
            return numbers;
        }

        /// <summary>
        /// Looks up a cached translation allowing minor differences from the
        /// exact key (typos, small wording changes) via bigram Dice similarity.
        /// Only entries with the same provider/language/model prefix and a
        /// similar text length are considered. Numbers in the text must match
        /// exactly so that quantity changes never reuse a stale translation.
        /// Requires EnableFuzzyCacheMatch.
        /// </summary>
        private static string GetFuzzyCachedTranslation(string cacheKeyPrefix, string normalizedText)
        {
            if (!Assistant.Properties.Settings.Default.EnableFuzzyCacheMatch
                || normalizedText.Length < 6)
                return null;

            List<string> textNumbers = ExtractNumbers(normalizedText);
            string bestKey = null;
            double bestScore = 0;
            lock (CacheLock)
            {
                foreach (KeyValuePair<string, string> pair in TranslationCache)
                {
                    string key = pair.Key;
                    if (!key.StartsWith(cacheKeyPrefix, StringComparison.Ordinal))
                        continue;
                    string candidate = key.Substring(cacheKeyPrefix.Length);
                    if (Math.Abs(candidate.Length - normalizedText.Length) > 2)
                        continue;
                    // Numbers must match exactly ("3 crates" != "4 crates").
                    List<string> cachedNumbers = ExtractNumbers(candidate);
                    if (cachedNumbers.Count != textNumbers.Count)
                        continue;
                    bool numbersEqual = true;
                    for (int i = 0; i < cachedNumbers.Count; i++)
                    {
                        if (cachedNumbers[i] != textNumbers[i])
                        {
                            numbersEqual = false;
                            break;
                        }
                    }
                    if (!numbersEqual)
                        continue;
                    double score = DiceCoefficient(candidate, normalizedText);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestKey = key;
                        if (score >= 0.98)
                            break;
                    }
                }
            }
            if (bestKey == null || bestScore < 0.9)
                return null;

            lock (CacheLock)
            {
                string value;
                if (TranslationCache.TryGetValue(bestKey, out value))
                    return value;
            }
            return null;
        }

        private static void CacheTranslation(string key, string value)
        {
            if (string.IsNullOrEmpty(value))
                return;
            lock (CacheLock)
            {
                if (TranslationCache.Count >= MaxCacheEntries)
                {
                    // Evict the oldest ~20% of entries instead of wiping the whole
                    // cache, so frequently used translations survive cache pressure.
                    int removeCount = TranslationCache.Count / 5;
                    foreach (string oldKey in new List<string>(TranslationCache.Keys))
                    {
                        if (removeCount-- <= 0)
                            break;
                        TranslationCache.Remove(oldKey);
                    }
                }
                TranslationCache[key] = value;
            }
            lock (CacheSaveLock)
            {
                cacheDirty = true;
            }
        }

        /// <summary>
        /// Target languages selectable in the program settings
        /// </summary>
        public static readonly KeyValuePair<string, string>[] TargetLanguages = new[]
        {
            new KeyValuePair<string, string>("zh-CN", "简体中文 (Simplified Chinese)"),
            new KeyValuePair<string, string>("zh-TW", "繁體中文 (Traditional Chinese)"),
            new KeyValuePair<string, string>("en", "English"),
            new KeyValuePair<string, string>("ja", "日本語 (Japanese)"),
            new KeyValuePair<string, string>("ko", "한국어 (Korean)"),
            new KeyValuePair<string, string>("fr", "Français (French)"),
            new KeyValuePair<string, string>("de", "Deutsch (German)"),
            new KeyValuePair<string, string>("es", "Español (Spanish)"),
            new KeyValuePair<string, string>("ru", "Русский (Russian)")
        };

        /// <summary>
        /// DeepSeek chat models selectable in the program settings.
        /// The legacy deepseek-chat / deepseek-reasoner names were retired on 2026-07-24.
        /// </summary>
        public static readonly string[] DeepSeekModels = new[]
        {
            "deepseek-v4-flash",
            "deepseek-v4-pro"
        };

        /// <summary>
        /// Doubao models selectable in the program settings. Volcano Ark accepts
        /// either a public model ID or an inference endpoint ID (ep-...) created
        /// in the Ark console; the model box is editable so you can type either.
        /// </summary>
        public static readonly string[] DoubaoModels = new[]
        {
            "doubao-seed-2.0-lite",
            "doubao-seed-2.0-mini",
            "doubao-seed-2.0-pro"
        };

        /// <summary>
        /// Default model suggestions for the generic OpenAI-compatible
        /// "Custom" provider. The list is replaced by the account's real
        /// model list once an API key is entered; players can also add
        /// their own model names via the + button.
        /// </summary>
        public static readonly string[] CustomDefaultModels = new[]
        {
            "qwen-turbo",
            "qwen-plus",
            "qwen-flash",
            "qwen-max",
            "doubao-seed-2.0-lite",
            "doubao-seed-2.0-pro"
        };

        /// <summary>
        /// Fixed model list for the Alibaba Coding Plan subscription.
        /// The plan keys (sk-sp-... / sk-w...) only work on
        /// coding.dashscope.aliyuncs.com and the plan has no /models
        /// discovery endpoint, so the models are hard-coded from the
        /// official plan page (recommended + more models).
        /// </summary>
        public static readonly string[] CodingPlanModels = new[]
        {
            "qwen3.7-plus",
            "qwen3.6-plus",
            "qwen3.5-plus",
            "kimi-k2.5",
            "glm-5",
            "glm-4.7",
            "MiniMax-M2.5",
            "qwen3-max-2026-01-23",
            "qwen3-coder-next",
            "qwen3-coder-plus"
        };

        /// <summary>
        /// A selectable AI provider preset for the generic Custom service.
        /// Choosing a preset fills the endpoint URL automatically; entering an
        /// API key then fetches the real model list. Auth: "bearer" (default,
        /// OpenAI-compatible), "none" (local servers such as Ollama),
        /// "anthropic" (Anthropic Messages API), "query" (Google Gemini,
        /// key passed as a query parameter).
        /// </summary>
        public sealed class AiProviderPreset
        {
            public string Name;
            public string Endpoint;
            public string Auth;
            public string DefaultModel;

            public AiProviderPreset(string name, string endpoint = null, string auth = "bearer", string defaultModel = null)
            {
                Name = name;
                Endpoint = endpoint ?? string.Empty;
                Auth = auth;
                DefaultModel = defaultModel ?? string.Empty;
            }
        }

        /// <summary>
        /// The built-in provider presets (Cline-style). Well-known services
        /// have a ready endpoint; the rest are selectable but need the player
        /// to fill in their own endpoint URL.
        /// </summary>
        public static readonly AiProviderPreset[] AiProviderPresets = new AiProviderPreset[]
        {
            new AiProviderPreset("Cline Usage-Billing"),
            new AiProviderPreset("ClinePass"),
            new AiProviderPreset("OpenAI ChatGPT Subscription", "https://api.openai.com/v1"),
            new AiProviderPreset("DeepSeek", "https://api.deepseek.com/v1"),
            new AiProviderPreset("Anthropic", "https://api.anthropic.com", "anthropic"),
            new AiProviderPreset("OpenRouter", "https://openrouter.ai/api/v1"),
            new AiProviderPreset("Ollama", "http://localhost:11434/v1", "none"),
            new AiProviderPreset("AWS Bedrock"),
            new AiProviderPreset("OpenAI Compatible"),
            new AiProviderPreset("LiteLLM"),
            new AiProviderPreset("Google Gemini", "https://generativelanguage.googleapis.com/v1beta/openai", "query"),
            new AiProviderPreset("302.AI", "https://api.302.ai/v1"),
            new AiProviderPreset("Abacus"),
            new AiProviderPreset("abliteration.ai"),
            new AiProviderPreset("AI Hub Mix"),
            new AiProviderPreset("AI-ROUTER"),
            new AiProviderPreset("ai&"),
            new AiProviderPreset("AKI.IO"),
            new AiProviderPreset("Alibaba", "https://dashscope.aliyuncs.com/compatible-mode/v1"),
            new AiProviderPreset("Alibaba (China)", "https://dashscope.aliyuncs.com/compatible-mode/v1"),
            new AiProviderPreset("Alibaba Coding Plan", "https://coding.dashscope.aliyuncs.com/v1"),
            new AiProviderPreset("Alibaba Coding Plan (China)", "https://coding.dashscope.aliyuncs.com/v1"),
            new AiProviderPreset("Alibaba Qwen", "https://dashscope.aliyuncs.com/compatible-mode/v1"),
            new AiProviderPreset("Alibaba Qwen Code", "https://dashscope.aliyuncs.com/compatible-mode/v1"),
            new AiProviderPreset("Alibaba Token Plan", "https://token-plan.cn-beijing.maas.aliyuncs.com/v1"),
            new AiProviderPreset("Alibaba Token Plan (China)", "https://token-plan.cn-beijing.maas.aliyuncs.com/v1"),
            new AiProviderPreset("Ambient"),
            new AiProviderPreset("AnyAPI"),
            new AiProviderPreset("AskSage"),
            new AiProviderPreset("Atomic Chat"),
            new AiProviderPreset("Auriko"),
            new AiProviderPreset("Bailing"),
            new AiProviderPreset("Baseten"),
            new AiProviderPreset("Berget.AI"),
            new AiProviderPreset("Blue Claw"),
            new AiProviderPreset("Cerebras", "https://api.cerebras.ai/v1"),
            new AiProviderPreset("Charm Hyper"),
            new AiProviderPreset("Chutes"),
            new AiProviderPreset("Clarifai"),
            new AiProviderPreset("Claude Code"),
            new AiProviderPreset("Claudinio"),
            new AiProviderPreset("CloudFerro Sherlock"),
            new AiProviderPreset("Cloudflare Workers AI"),
            new AiProviderPreset("CoralBricks"),
            new AiProviderPreset("Cortecs"),
            new AiProviderPreset("CrofAI"),
            new AiProviderPreset("CrossModel"),
            new AiProviderPreset("Crusoe"),
            new AiProviderPreset("D.Run (China)"),
            new AiProviderPreset("DaoXE"),
            new AiProviderPreset("Databricks"),
            new AiProviderPreset("Dify"),
            new AiProviderPreset("DigitalOcean"),
            new AiProviderPreset("DInference"),
            new AiProviderPreset("Doubao", "https://ark.cn-beijing.volces.com/api/v3"),
            new AiProviderPreset("EBCloud"),
            new AiProviderPreset("Eden AI"),
            new AiProviderPreset("EmpirioLabs AI"),
            new AiProviderPreset("evroc"),
            new AiProviderPreset("FastRouter"),
            new AiProviderPreset("Fireworks AI", "https://api.fireworks.ai/inference/v1"),
            new AiProviderPreset("FreeModel"),
            new AiProviderPreset("Friendli", "https://api.friendli.ai/server/v1"),
            new AiProviderPreset("FrogBot"),
            new AiProviderPreset("GitHub Copilot"),
            new AiProviderPreset("GitHub Copilot (VS Code LM)"),
            new AiProviderPreset("GMI Cloud", "https://api.gmicloud.ai/v1"),
            new AiProviderPreset("Google Vertex AI"),
            new AiProviderPreset("GreenPT"),
            new AiProviderPreset("Groq", "https://api.groq.com/openai/v1"),
            new AiProviderPreset("Helicone", "https://oai.helicone.ai/v1"),
            new AiProviderPreset("Hetzner"),
            new AiProviderPreset("HiCap"),
            new AiProviderPreset("HPC-AI"),
            new AiProviderPreset("Huawei Cloud MaaS"),
            new AiProviderPreset("Hugging Face", "https://router.huggingface.co/v1"),
            new AiProviderPreset("iFlow"),
            new AiProviderPreset("Impossibl"),
            new AiProviderPreset("Inception"),
            new AiProviderPreset("Inceptron"),
            new AiProviderPreset("Inference"),
            new AiProviderPreset("InferX"),
            new AiProviderPreset("Infomaniak"),
            new AiProviderPreset("IO.NET"),
            new AiProviderPreset("Jiekou.AI"),
            new AiProviderPreset("Kenari"),
            new AiProviderPreset("Kilo Gateway"),
            new AiProviderPreset("Kimi For Coding", "https://api.moonshot.cn/v1"),
            new AiProviderPreset("KUAE Cloud Coding Plan"),
            new AiProviderPreset("Lilac"),
            new AiProviderPreset("Llama"),
            new AiProviderPreset("LLM Gateway"),
            new AiProviderPreset("LLMTR"),
            new AiProviderPreset("LM Studio", "http://localhost:1234/v1", "none"),
            new AiProviderPreset("LongCat"),
            new AiProviderPreset("LucidQuery"),
            new AiProviderPreset("Lynkr"),
            new AiProviderPreset("Meganova"),
            new AiProviderPreset("Meta"),
            new AiProviderPreset("MiniMax (minimax.io)", "https://api.minimax.io/v1"),
            new AiProviderPreset("MiniMax (minimaxi.com)", "https://api.minimaxi.com/v1"),
            new AiProviderPreset("MiniMax Token Plan (minimax.io)"),
            new AiProviderPreset("MiniMax Token Plan (minimaxi.com)"),
            new AiProviderPreset("Mistral", "https://api.mistral.ai/v1"),
            new AiProviderPreset("Mixlayer"),
            new AiProviderPreset("Moark"),
            new AiProviderPreset("Modal"),
            new AiProviderPreset("Model Oracle AI"),
            new AiProviderPreset("Modelis"),
            new AiProviderPreset("ModelScope", "https://api-inference.modelscope.cn/v1"),
            new AiProviderPreset("Moonshot AI", "https://api.moonshot.cn/v1"),
            new AiProviderPreset("Moonshot AI (China)", "https://api.moonshot.cn/v1"),
            new AiProviderPreset("Morph"),
            new AiProviderPreset("NanoGPT"),
            new AiProviderPreset("NEAR AI Cloud"),
            new AiProviderPreset("Nebius Token Factory", "https://api.nebius.com/v1"),
            new AiProviderPreset("Neon"),
            new AiProviderPreset("Neuralwatt"),
            new AiProviderPreset("Nous Research"),
            new AiProviderPreset("Nova"),
            new AiProviderPreset("NovitaAI", "https://api.novita.ai/v3/openai"),
            new AiProviderPreset("Nvidia", "https://integrate.api.nvidia.com/v1"),
            new AiProviderPreset("Ofox"),
            new AiProviderPreset("OpenAI", "https://api.openai.com/v1"),
            new AiProviderPreset("OpenAI Codex CLI"),
            new AiProviderPreset("OpenCode"),
            new AiProviderPreset("OpenCode Go"),
            new AiProviderPreset("Oracle Code Assist"),
            new AiProviderPreset("OrcaRouter"),
            new AiProviderPreset("OVHcloud AI Endpoints"),
            new AiProviderPreset("Perplexity Agent"),
            new AiProviderPreset("Pioneer"),
            new AiProviderPreset("Poe"),
            new AiProviderPreset("Poolside", "https://api.poolside.ai/v1"),
            new AiProviderPreset("Privatemode AI"),
            new AiProviderPreset("QiHang"),
            new AiProviderPreset("Qiniu"),
            new AiProviderPreset("Regolo AI"),
            new AiProviderPreset("Requesty", "https://router.requesty.ai/v1"),
            new AiProviderPreset("routing.run"),
            new AiProviderPreset("Sakana AI"),
            new AiProviderPreset("SambaNova", "https://api.sambanova.ai/v1"),
            new AiProviderPreset("SAP AI Core"),
            new AiProviderPreset("Sarvam AI"),
            new AiProviderPreset("Scaleway"),
            new AiProviderPreset("SCX.ai"),
            new AiProviderPreset("SiliconFlow", "https://api.siliconflow.cn/v1"),
            new AiProviderPreset("SiliconFlow (China)", "https://api.siliconflow.cn/v1"),
            new AiProviderPreset("Snowflake Cortex"),
            new AiProviderPreset("STACKIT"),
            new AiProviderPreset("StepFun (China)", "https://api.stepfun.com/v1"),
            new AiProviderPreset("StepFun (Global)", "https://api.stepfun.com/v1"),
            new AiProviderPreset("StepFun Step Plan (China)"),
            new AiProviderPreset("StepFun Step Plan (Global)"),
            new AiProviderPreset("Subconscious"),
            new AiProviderPreset("submodel"),
            new AiProviderPreset("Synthetic"),
            new AiProviderPreset("Tencent Coding Plan (China)"),
            new AiProviderPreset("Tencent Token Plan"),
            new AiProviderPreset("Tencent TokenHub"),
            new AiProviderPreset("TensorX"),
            new AiProviderPreset("The Grid AI"),
            new AiProviderPreset("Thinking Machines"),
            new AiProviderPreset("Tinfoil"),
            new AiProviderPreset("Together AI", "https://api.together.xyz/v1"),
            new AiProviderPreset("TrustedRouter"),
            new AiProviderPreset("Umans AI"),
            new AiProviderPreset("Umans AI Coding Plan"),
            new AiProviderPreset("UnoRouter"),
            new AiProviderPreset("Upstage", "https://api.upstage.ai/v1/solar"),
            new AiProviderPreset("Vercel AI Gateway", "https://gateway.vercel.ai/v1"),
            new AiProviderPreset("Vercel V0"),
            new AiProviderPreset("Vivgrid"),
            new AiProviderPreset("Vultr"),
            new AiProviderPreset("Wafer"),
            new AiProviderPreset("Weights & Biases"),
            new AiProviderPreset("xAI", "https://api.x.ai/v1"),
            new AiProviderPreset("Xiaomi"),
            new AiProviderPreset("Xiaomi Token Plan (China)"),
            new AiProviderPreset("Xiaomi Token Plan (Europe)"),
            new AiProviderPreset("Xiaomi Token Plan (Singapore)"),
            new AiProviderPreset("Xpersona"),
            new AiProviderPreset("Z.AI"),
            new AiProviderPreset("Z.AI Coding Plan"),
            new AiProviderPreset("Zeldoc"),
            new AiProviderPreset("Zenifra"),
            new AiProviderPreset("ZenMux"),
            new AiProviderPreset("Zhipu AI", "https://open.bigmodel.cn/api/paas/v4"),
            new AiProviderPreset("Zhipu AI Coding Plan")
        };

        public static string GetLanguageDisplayName(string code)
        {
            foreach (KeyValuePair<string, string> pair in TargetLanguages)
                if (pair.Key == code)
                    return pair.Value;
            return code;
        }

        /// <summary>
        /// Translates the text using the selected provider.
        /// Timestamps and links are preserved as-is; text inside brackets is
        /// translated while the bracket characters stay half-width.
        /// </summary>
        public static string Translate(string text, string targetLanguage, string sourceLanguage, string provider, string apiKey, string model, string prompt)
        {
            return Translate(text, targetLanguage, sourceLanguage, provider, apiKey, model, prompt, "casual");
        }

        /// <summary>
        /// Translates the text using the selected provider with a translation style.
        /// Supported styles: casual (口语), formal (正式), literary (书面).
        /// Only AI providers (DeepSeek) honour the style; Google ignores it.
        /// </summary>
        public static string Translate(string text, string targetLanguage, string sourceLanguage, string provider, string apiKey, string model, string prompt, string style, string reasoningSpeed = null, string endpoint = null)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;

            // During a rate-limit cooldown the provider is still throttled, so
            // fail fast instead of burning more requests (the caller falls back
            // to the original text). The error log throttles these messages.
            if (IsInRateLimitCooldown())
                throw new InvalidOperationException("接口限流冷却中，请稍后再试");

            TranslationStats.RecordTranslation(text);

            // Protect special nouns (place names etc.) before anything else so
            // that they are restored as the target-language translation from
            // the special-nouns dictionaries afterwards.
            List<string> snPlaceholders = null;
            List<string> snReplacements = null;
            string workText = text;
            if (SpecialNounsController.HasNouns)
            {
                snPlaceholders = new List<string>();
                snReplacements = new List<string>();
                workText = SpecialNounsController.Protect(text, targetLanguage, snPlaceholders, snReplacements);
            }

            string normalizedText = NormalizeCacheKey(text);
            string contextSignature = string.Empty;
            if (Assistant.Properties.Settings.Default.EnableAIContextTranslation)
            {
                // When AI context translation is on, the chat history is part
                // of the request, so it must be part of the cache key too or
                // stale (context-free) answers would be served from the cache.
                // Only a short hash is stored so a 256K-token history does not
                // make every cache key megabytes long.
                contextSignature = "|ctx:" + BuildChatContextSignature(model);
            }
            string cacheKey = "p:" + (provider ?? string.Empty) + "|e:" + (endpoint ?? string.Empty) + "|s:" + (sourceLanguage ?? string.Empty) + "|t:" + (targetLanguage ?? string.Empty)
                + "|m:" + (model ?? string.Empty) + "|y:" + (style ?? string.Empty) + "|r:" + (reasoningSpeed ?? string.Empty) + "|q:" + (prompt ?? string.Empty) + contextSignature + "|" + normalizedText;
            if (Assistant.Properties.Settings.Default.EnableTranslationCache)
            {
                string cached = GetCachedTranslation(cacheKey);
                if (cached != null)
                {
                    lock (CacheLock)
                        ++_cacheHits;
                    return StripEnvelopeTags(cached);
                }
                string prefix = cacheKey.Substring(0, cacheKey.Length - normalizedText.Length);
                string fuzzy = GetFuzzyCachedTranslation(prefix, normalizedText);
                if (fuzzy != null)
                {
                    lock (CacheLock)
                    {
                        ++_cacheHits;
                        ++_fuzzyCacheHits;
                    }
                    LogEvent("翻译", "缓存模糊命中: " + Short(text));
                    return StripEnvelopeTags(fuzzy);
                }
            }

            string result;
            if (string.Equals(provider, "DeepSeek", StringComparison.OrdinalIgnoreCase))
                result = TranslateWithDeepSeek(workText, targetLanguage, sourceLanguage, apiKey, model, prompt, style,
                    reasoningSpeed ?? Assistant.Properties.Settings.Default.DeepSeekReasoningSpeed);
            else if (string.Equals(provider, "DeepL", StringComparison.OrdinalIgnoreCase))
                result = TranslateWithDeepL(workText, targetLanguage, sourceLanguage, apiKey);
            else if (string.Equals(provider, "Doubao", StringComparison.OrdinalIgnoreCase))
                result = TranslateWithDoubao(workText, targetLanguage, sourceLanguage, apiKey, model, prompt, style);
            else if (string.Equals(provider, "Custom", StringComparison.OrdinalIgnoreCase))
                result = TranslateWithCustom(workText, targetLanguage, sourceLanguage, apiKey, endpoint, model, prompt, style);
            else if (string.Equals(provider, "Index", StringComparison.OrdinalIgnoreCase))
                result = TranslateWithCustom(workText, targetLanguage, sourceLanguage, string.Empty, IndexTranslateEndpoint,
                    string.IsNullOrWhiteSpace(model) ? IndexDefaultModel : model, prompt, style);
            else if (string.Equals(provider, "Zoom", StringComparison.OrdinalIgnoreCase))
                result = TranslateWithZoom(workText, targetLanguage, sourceLanguage, apiKey);
            else
                result = Translate(workText, targetLanguage, sourceLanguage);

            // Never let the provider's prompt-envelope tags leak into the chat.
            result = StripEnvelopeTags(result);

            // Put the protected special nouns back as their translations.
            if (snPlaceholders != null && snPlaceholders.Count > 0)
                result = SpecialNounsController.Restore(result, snPlaceholders, snReplacements);

            LogEvent("翻译", (string.IsNullOrEmpty(provider) ? "Google" : provider) + " | " + Short(text) + " => " + Short(result));
            if (Assistant.Properties.Settings.Default.EnableTranslationCache)
                CacheTranslation(cacheKey, result);
            return result;
        }

        /// <summary>
        /// Translates the text using the free Google Translate endpoint.
        /// Timestamps and links are preserved as-is; text inside brackets is
        /// translated while the bracket characters stay half-width.
        /// Several mirror endpoints are tried in order (different hosts and
        /// client tokens have independent rate limits), so a 429 on one source
        /// automatically falls through to the next instead of failing.
        /// </summary>
        public static string Translate(string text, string targetLanguage, string sourceLanguage)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;

            string normalizedText = NormalizeCacheKey(text);
            string cacheKey = "g|s:" + (sourceLanguage ?? string.Empty) + "|t:" + (targetLanguage ?? string.Empty) + "|" + normalizedText;
            if (Assistant.Properties.Settings.Default.EnableTranslationCache)
            {
                string cached = GetCachedTranslation(cacheKey);
                if (cached != null)
                {
                    lock (CacheLock)
                        ++_cacheHits;
                    return StripEnvelopeTags(cached);
                }
                string prefix = cacheKey.Substring(0, cacheKey.Length - normalizedText.Length);
                string fuzzy = GetFuzzyCachedTranslation(prefix, normalizedText);
                if (fuzzy != null)
                {
                    lock (CacheLock)
                    {
                        ++_cacheHits;
                        ++_fuzzyCacheHits;
                    }
                    LogEvent("翻译", "缓存模糊命中: " + Short(text));
                    return StripEnvelopeTags(fuzzy);
                }
            }

            List<string> protectedTokens = new List<string>();
            string protectedText = ProtectTokens(text, protectedTokens);

            string sl = Uri.EscapeDataString(string.IsNullOrWhiteSpace(sourceLanguage) ? "auto" : sourceLanguage);
            string tl = Uri.EscapeDataString(targetLanguage);
            string q = Uri.EscapeDataString(protectedText);

            // Honour the user's source choice ("auto" tries every mirror).
            IEnumerable<GoogleTranslateSource> sources = GetSelectedGoogleSources();

            // Try every selected source in order. A rate-limited source (429)
            // falls through to the next one; only when all of them are
            // throttled does the app enter the cooldown window.
            WebException lastRateLimit = null;
            foreach (GoogleTranslateSource source in sources)
            {
                string url = string.Format(source.Url, sl, tl, q);
                try
                {
                    // TryGoogleEndpoint already parses the answer and returns
                    // the translation text (null = this mirror failed).
                    string translated = TryGoogleEndpoint(url);
                    if (string.IsNullOrEmpty(translated))
                        continue; // failed mirror, try the next one

                    ClearRateLimitCooldown();
                    TranslationStats.RecordApiCallEstimated(text);
                    string result = NormalizePunctuation(RestoreTokens(translated, protectedTokens));
                    if (Assistant.Properties.Settings.Default.EnableTranslationCache)
                        CacheTranslation(cacheKey, result);
                    return result;
                }
                catch (WebException ex)
                {
                    lastRateLimit = ex; // 429: try the next mirror
                }
            }

            if (lastRateLimit != null)
            {
                EnterRateLimitCooldown();
                LogEvent("翻译", "所有 Google 翻译源均被限流(429)，暂停翻译 " + (int)RateLimitCooldown.TotalSeconds + " 秒");
                throw lastRateLimit;
            }
            throw new WebException("所有 Google 翻译源均不可用。");
        }

        /// <summary>
        /// Returns the Google Translate mirror sources the user selected in the
        /// settings. "auto" (default) returns all mirrors so the app can fall
        /// through on 429; any other value returns only that single mirror.
        /// </summary>
        private static IEnumerable<GoogleTranslateSource> GetSelectedGoogleSources()
        {
            string selected = Assistant.Properties.Settings.Default.GoogleTranslateSource;
            if (string.IsNullOrWhiteSpace(selected) || string.Equals(selected, "auto", StringComparison.OrdinalIgnoreCase))
                return GoogleTranslateSources;
            foreach (GoogleTranslateSource source in GoogleTranslateSources)
            {
                if (string.Equals(source.Id, selected, StringComparison.OrdinalIgnoreCase))
                    return new[] { source };
            }
            return GoogleTranslateSources;
        }

        /// <summary>
        /// Calls one Google Translate mirror once and returns the parsed
        /// translation. Returns null for non-rate-limit failures (network
        /// errors, bad answers) so the caller can try the next mirror.
        /// </summary>
        private static string TryGoogleEndpoint(string url)
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.UserAgent = "Mozilla/5.0";
                req.Timeout = 10000;
                string json;
                using (HttpWebResponse response = (HttpWebResponse)req.GetResponse())
                using (Stream stream = response.GetResponseStream())
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                    json = reader.ReadToEnd();
                return ParseTranslation(json);
            }
            catch (WebException ex)
            {
                HttpWebResponse error = ex.Response as HttpWebResponse;
                if (error != null && (int)error.StatusCode == 429)
                    throw; // rate limited: let the caller switch mirrors
                return null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Translates the text using a DeepSeek chat model.
        /// </summary>
        public static string TranslateWithDeepSeek(string text, string targetLanguage, string sourceLanguage, string apiKey, string model, string prompt)
        {
            return TranslateWithDeepSeek(text, targetLanguage, sourceLanguage, apiKey, model, prompt, "casual", null);
        }

        /// <summary>
        /// Translates the text using a DeepSeek chat model with a translation style.
        /// reasoningSpeed controls how much the model thinks before answering:
        /// "fast" (low effort, quickest), "standard" (default) or "high"
        /// (deep reasoning, slowest but most careful).
        /// </summary>
        public static string TranslateWithDeepSeek(string text, string targetLanguage, string sourceLanguage, string apiKey, string model, string prompt, string style, string reasoningSpeed = null)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new InvalidOperationException("DeepSeek API key is missing.");
            if (string.IsNullOrWhiteSpace(model))
                model = "deepseek-v4-flash";

            List<string> protectedTokens = new List<string>();
            string protectedText = ProtectTokens(text, protectedTokens);

            string languageName = GetLanguageDisplayName(targetLanguage);
            string sourceNote = string.IsNullOrWhiteSpace(sourceLanguage)
                ? "Detect the source language automatically."
                : "The source language is " + GetLanguageDisplayName(sourceLanguage) + " (" + sourceLanguage + ").";
            string styleNote = "casual".Equals(style, StringComparison.OrdinalIgnoreCase)
                ? "Use a casual, conversational tone."
                : "formal".Equals(style, StringComparison.OrdinalIgnoreCase)
                    ? "Use a formal, polite and proper tone."
                    : "Use a literary, written and refined tone.";
            string systemPrompt = "You are a chat translator. " + sourceNote + " Translate the user's message into " + languageName + " (" + targetLanguage + "). Output only the translation without any explanations or quotes. Never translate or alter the GTB placeholder tokens. Never translate proper names, player names, place names, brand names, group names or common abbreviations (e.g. OOC, LFG, EMS, SASP); keep them exactly as written. Keep the overall meaning and tone of the original message. " + styleNote;
            systemPrompt = AppendChatContext(systemPrompt, model);
            if (!string.IsNullOrWhiteSpace(prompt))
                systemPrompt += " " + prompt.Trim();
            Dictionary<string, object> payloadDict = new Dictionary<string, object>
            {
                { "model", model },
                { "messages", new object[]
                    {
                        new Dictionary<string, object> { { "role", "system" }, { "content", systemPrompt } },
                        new Dictionary<string, object> { { "role", "user" }, { "content", protectedText } }
                    }
                },
                { "temperature", 0.3 },
                { "stream", false },
                { "max_tokens", 4096 }
            };
            if ("fast".Equals(reasoningSpeed, StringComparison.OrdinalIgnoreCase))
                payloadDict["reasoning_effort"] = "low";
            else if ("high".Equals(reasoningSpeed, StringComparison.OrdinalIgnoreCase))
                payloadDict["reasoning_effort"] = "high";
            string payload = new JavaScriptSerializer().Serialize(payloadDict);

            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(DeepSeekChatUrl);
            request.Method = "POST";
            request.ContentType = "application/json";
            request.UserAgent = "Mozilla/5.0";
            request.Timeout = 30000;
            request.Headers["Authorization"] = "Bearer " + apiKey;

            byte[] body = Encoding.UTF8.GetBytes(payload);
            using (Stream requestStream = request.GetRequestStream())
                requestStream.Write(body, 0, body.Length);

            string responseJson;
            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            using (Stream stream = response.GetResponseStream())
            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                responseJson = reader.ReadToEnd();

            string translated = ParseDeepSeekResponse(responseJson);
            int usageIn, usageOut;
            int usageTotal = ParseUsageTokens(responseJson, out usageIn, out usageOut);
            TranslationStats.RecordApiCall(usageTotal);
            ApiUsageTracker.RecordUsage(model, usageIn, usageOut);
            return NormalizePunctuation(RestoreTokens(translated, protectedTokens));
        }

        /// <summary>
        /// Translates the text using the DeepL API.
        /// The free endpoint is tried first, then the pro endpoint for paid keys.
        /// </summary>
        public static string TranslateWithDeepL(string text, string targetLanguage, string sourceLanguage, string apiKey)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new InvalidOperationException("DeepL API key is missing.");

            List<string> protectedTokens = new List<string>();
            string protectedText = ProtectTokens(text, protectedTokens);

            string target = DeepLTargetLanguage(targetLanguage);
            string source = (string.IsNullOrWhiteSpace(sourceLanguage) || string.Equals(sourceLanguage, "auto", StringComparison.OrdinalIgnoreCase))
                ? null
                : DeepLSourceLanguage(sourceLanguage);

            Dictionary<string, object> payload = new Dictionary<string, object>
            {
                { "text", new[] { protectedText } },
                { "target_lang", target }
            };
            if (!string.IsNullOrEmpty(source))
                payload["source_lang"] = source;

            string json = new JavaScriptSerializer().Serialize(payload);
            string responseJson = PostDeepL(json, apiKey);

            Dictionary<string, object> response = new JavaScriptSerializer().DeserializeObject(responseJson) as Dictionary<string, object>;
            object[] translations = response != null && response.ContainsKey("translations") ? response["translations"] as object[] : null;
            if (translations == null || translations.Length == 0)
                throw new InvalidOperationException("DeepL returned no translations.");

            Dictionary<string, object> first = translations[0] as Dictionary<string, object>;
            string translated = first != null && first.ContainsKey("text") ? first["text"] as string : null;
            if (string.IsNullOrEmpty(translated))
                return text;

            TranslationStats.RecordApiCallEstimated(text);
            ApiUsageTracker.RecordUsageEstimated("DeepL", text);
            return NormalizePunctuation(RestoreTokens(translated, protectedTokens));
        }

        /// <summary>
        /// Translates the text using the Doubao (Volcano Ark) API.
        /// The endpoint is OpenAI-compatible; new Ark users get free tokens
        /// (up to 500k per model) so chat translation is effectively free.
        /// </summary>
        public static string TranslateWithDoubao(string text, string targetLanguage, string sourceLanguage, string apiKey, string model, string prompt)
        {
            return TranslateWithDoubao(text, targetLanguage, sourceLanguage, apiKey, model, prompt, "casual");
        }

        /// <summary>
        /// Translates the text using the Doubao (Volcano Ark) API with a style.
        /// </summary>
        public static string TranslateWithDoubao(string text, string targetLanguage, string sourceLanguage, string apiKey, string model, string prompt, string style)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new InvalidOperationException("Doubao API key is missing.");
            if (string.IsNullOrWhiteSpace(model))
                model = "doubao-seed-2.0-lite";
            return PostOpenAiCompatible(DoubaoChatUrl, text, targetLanguage, sourceLanguage, apiKey, model, prompt, style);
        }

        /// <summary>
        /// Translates the text using any OpenAI-compatible service (Aliyun
        /// Bailian / DashScope, DeepSeek, Ollama, LM Studio, ...). The user
        /// provides the base endpoint URL, API key and model name.
        /// </summary>
        public static string TranslateWithCustom(string text, string targetLanguage, string sourceLanguage, string apiKey, string endpoint, string model, string prompt)
        {
            return TranslateWithCustom(text, targetLanguage, sourceLanguage, apiKey, endpoint, model, prompt, "casual");
        }

        /// <summary>
        /// Translates the text using any OpenAI-compatible service with a style.
        /// Anthropic endpoints use the Messages API automatically; Google
        /// Gemini (generativelanguage.googleapis.com) passes the key as a
        /// query parameter.
        /// </summary>
        public static string TranslateWithCustom(string text, string targetLanguage, string sourceLanguage, string apiKey, string endpoint, string model, string prompt, string style)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;
            if (string.IsNullOrWhiteSpace(endpoint))
                throw new InvalidOperationException("Endpoint is missing.");
            string baseUrl = endpoint.TrimEnd('/');
            // The Bilibili Index-Translate public endpoint works without an
            // API key, so don't require one there.
            bool keyless = IsKeylessEndpoint(baseUrl);
            if (string.IsNullOrWhiteSpace(apiKey) && !keyless)
                throw new InvalidOperationException("API key is missing.");
            if (baseUrl.IndexOf("api.anthropic.com", StringComparison.OrdinalIgnoreCase) >= 0)
                return TranslateWithAnthropic(text, targetLanguage, sourceLanguage, apiKey, model, prompt, style);
            if (string.IsNullOrWhiteSpace(model))
                model = "qwen-plus";
            string chatUrl = baseUrl + "/chat/completions";
            if (baseUrl.IndexOf("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase) >= 0)
                chatUrl += "?key=" + Uri.EscapeDataString(apiKey);
            return PostOpenAiCompatible(chatUrl, text, targetLanguage, sourceLanguage, apiKey, model, prompt, style);
        }

        /// <summary>
        /// Whether an endpoint is a known free/anonymous service that accepts
        /// OpenAI-compatible requests without an API key.
        /// </summary>
        private static bool IsKeylessEndpoint(string endpoint)
        {
            return !string.IsNullOrWhiteSpace(endpoint)
                && endpoint.IndexOf("index-translate.bilibili.com", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Translates the text using the Anthropic Messages API
        /// (POST /v1/messages with x-api-key and anthropic-version headers).
        /// </summary>
        public static string TranslateWithAnthropic(string text, string targetLanguage, string sourceLanguage, string apiKey, string model, string prompt, string style)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new InvalidOperationException("Anthropic API key is missing.");
            if (string.IsNullOrWhiteSpace(model))
                model = "claude-3-7-sonnet-20250219";

            List<string> protectedTokens = new List<string>();
            string protectedText = ProtectTokens(text, protectedTokens);

            string languageName = GetLanguageDisplayName(targetLanguage);
            string sourceNote = string.IsNullOrWhiteSpace(sourceLanguage)
                ? "Detect the source language automatically."
                : "The source language is " + GetLanguageDisplayName(sourceLanguage) + " (" + sourceLanguage + ").";
            string styleNote = "casual".Equals(style, StringComparison.OrdinalIgnoreCase)
                ? "Use a casual, conversational tone."
                : "formal".Equals(style, StringComparison.OrdinalIgnoreCase)
                    ? "Use a formal, polite and proper tone."
                    : "Use a literary, written and refined tone.";
            string systemPrompt = "You are a chat translator. " + sourceNote + " Translate the user's message into " + languageName + " (" + targetLanguage + "). Output only the translation without any explanations or quotes. Never translate or alter the GTB placeholder tokens. Never translate proper names, player names, place names, brand names, group names or common abbreviations (e.g. OOC, LFG, EMS, SASP); keep them exactly as written. Keep the overall meaning and tone of the original message. " + styleNote;
            systemPrompt = AppendChatContext(systemPrompt, model);
            if (!string.IsNullOrWhiteSpace(prompt))
                systemPrompt += " " + prompt.Trim();

            string payload = new JavaScriptSerializer().Serialize(new Dictionary<string, object>
            {
                { "model", model },
                { "max_tokens", 2048 },
                { "system", systemPrompt },
                { "messages", new object[]
                    {
                        new Dictionary<string, object> { { "role", "user" }, { "content", protectedText } }
                    }
                }
            });

            HttpWebRequest request = (HttpWebRequest)WebRequest.Create("https://api.anthropic.com/v1/messages");
            request.Method = "POST";
            request.ContentType = "application/json";
            request.UserAgent = "Mozilla/5.0";
            request.Timeout = 30000;
            request.Headers["x-api-key"] = apiKey;
            request.Headers["anthropic-version"] = "2023-06-01";

            byte[] body = Encoding.UTF8.GetBytes(payload);
            using (Stream requestStream = request.GetRequestStream())
                requestStream.Write(body, 0, body.Length);

            string responseJson;
            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            using (Stream stream = response.GetResponseStream())
            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                responseJson = reader.ReadToEnd();

            string translated = string.Empty;
            try
            {
                Dictionary<string, object> parsed = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(responseJson);
                if (parsed != null && parsed.ContainsKey("content") && parsed["content"] is ArrayList blocks)
                {
                    foreach (object block in blocks)
                    {
                        if (block is Dictionary<string, object> item && item.ContainsKey("text") && item["text"] is string textPart)
                            translated += textPart;
                    }
                }
            }
            catch { /* keep empty on parse failure */ }
            TranslationStats.RecordApiCall(0);
            ApiUsageTracker.RecordUsageEstimated(model, text);
            return NormalizePunctuation(RestoreTokens(translated, protectedTokens));
        }

        /// <summary>
        /// Fetches the models available to the given API key for the
        /// OpenAI-compatible providers (DeepSeek / Doubao / Custom). Returns
        /// null when the provider has no model-list endpoint or on any
        /// failure, so the caller can keep its built-in static list.
        /// </summary>
        public static List<string> FetchModelList(string provider, string apiKey, string endpoint = null)
        {
            // The send-translation panel reuses the same services under a
            // "Send" prefix; normalize it so model discovery behaves exactly
            // like the chat panel with the same key/endpoint.
            if (provider != null && provider.StartsWith("Send", StringComparison.OrdinalIgnoreCase) && provider.Length > 4)
                provider = provider.Substring(4);
            string url;
            string auth = "bearer";
            if (string.Equals(provider, "DeepSeek", StringComparison.OrdinalIgnoreCase))
                url = "https://api.deepseek.com/v1/models";
            else if (string.Equals(provider, "Doubao", StringComparison.OrdinalIgnoreCase))
                url = "https://ark.cn-beijing.volces.com/api/v3/models";
            else if (string.Equals(provider, "Custom", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(endpoint))
                {
                    LogEvent("翻译", "模型列表（" + provider + "）：未填写 API 端点，无法获取账号模型列表，请在端点框选择预设或手动填写");
                    return null;
                }
                string baseUrl = endpoint.TrimEnd('/');
                if (IsKeylessEndpoint(baseUrl))
                    auth = "none"; // Bilibili Index-Translate needs no API key
                if (baseUrl.IndexOf("api.openai.com", StringComparison.OrdinalIgnoreCase) >= 0
                    && !string.IsNullOrWhiteSpace(apiKey)
                    && !apiKey.StartsWith("sk-proj-", StringComparison.OrdinalIgnoreCase))
                {
                    // OpenAI official endpoint only accepts official keys
                    // (sk-proj-...). Third-party relay keys (sk-z..., etc.)
                    // must be used with the relay's own base URL instead.
                    LogEvent("翻译", "模型列表（" + provider + "）：端点是 OpenAI 官方（api.openai.com），但 Key 不是 sk-proj- 开头的官方 Key，若为第三方中转 Key 请将端点框改为中转站的 API 地址");
                }
                if (baseUrl.IndexOf("coding.dashscope.aliyuncs.com", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    // Alibaba Coding Plan has no /models endpoint (all paths
                    // return 404); the plan ships a fixed model menu.
                    LogEvent("翻译", "模型列表（" + provider + "）：检测到阿里云 Coding Plan 端点，已使用套餐固定模型列表");
                    return new List<string>(CodingPlanModels);
                }
                if (baseUrl.IndexOf("api.anthropic.com", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    // Anthropic model list: x-api-key + anthropic-version.
                    auth = "anthropic";
                    if (!baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
                        baseUrl += "/v1";
                    url = baseUrl + "/models";
                }
                else
                {
                    url = baseUrl + "/models";
                    if (baseUrl.IndexOf("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase) >= 0)
                        auth = "query"; // Gemini: key goes in the query string
                }
            }
            else if (string.Equals(provider, "Index", StringComparison.OrdinalIgnoreCase))
            {
                // Bilibili Index-Translate: public free endpoint, no API key.
                url = IndexTranslateEndpoint + "/models";
                auth = "none";
            }
            else
                return null;
            if (string.IsNullOrWhiteSpace(apiKey) && !string.Equals(auth, "none", StringComparison.OrdinalIgnoreCase))
                return null;

            if (string.Equals(auth, "query", StringComparison.OrdinalIgnoreCase))
                url += (url.Contains("?") ? "&" : "?") + "key=" + Uri.EscapeDataString(apiKey);

            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "GET";
            request.UserAgent = "Mozilla/5.0";
            request.Timeout = 15000;
            if (string.Equals(auth, "anthropic", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers["x-api-key"] = apiKey;
                request.Headers["anthropic-version"] = "2023-06-01";
            }
            else if (!string.IsNullOrWhiteSpace(apiKey) && !string.Equals(auth, "none", StringComparison.OrdinalIgnoreCase))
                request.Headers["Authorization"] = "Bearer " + apiKey;

            string responseJson;
            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            using (Stream stream = response.GetResponseStream())
            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                responseJson = reader.ReadToEnd();

            List<string> models = new List<string>();
            Dictionary<string, object> parsed = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(responseJson);
            if (parsed != null && parsed.ContainsKey("data") && parsed["data"] is ArrayList entries)
            {
                bool indexProvider = string.Equals(provider, "Index", StringComparison.OrdinalIgnoreCase);
                foreach (object entry in entries)
                {
                    if (entry is Dictionary<string, object> item && item.ContainsKey("id") && item["id"] is string id
                        && !string.IsNullOrWhiteSpace(id))
                    {
                        RecordModelContextInfo(item, id);
                        // Echo models are speech-only (/api/echo/...) and cannot
                        // be used through chat/completions - keep them out of
                        // the selectable text-translation model list.
                        if (indexProvider && id.IndexOf("Echo", StringComparison.OrdinalIgnoreCase) >= 0)
                            continue;
                        models.Add(id);
                    }
                }
            }
            if (models.Count == 0)
            {
                // Surface the provider's actual reply so a "no models" result
                // can be diagnosed without guessing at the response shape.
                string body = responseJson ?? string.Empty;
                if (body.Length > 300)
                    body = body.Substring(0, 300) + "...";
                LogEvent("翻译", "模型列表解析失败（" + provider + "）：接口响应未包含可用的 data[].id，原始响应：" + body);
            }
            return models;
        }

        /// <summary>
        /// Translates the text using the Zoom Translator API (fast mode).
        /// Zoom only translates between English and one of its supported
        /// languages, so the source side defaults to en-US when not given.
        /// </summary>
        public static string TranslateWithZoom(string text, string targetLanguage, string sourceLanguage, string apiKey)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new InvalidOperationException("Zoom API token is missing.");

            List<string> protectedTokens = new List<string>();
            string protectedText = ProtectTokens(text, protectedTokens);

            string target = ZoomTargetLanguage(targetLanguage);
            if (string.IsNullOrEmpty(target))
                throw new InvalidOperationException("Zoom Translator does not support the selected target language.");
            string source = ZoomSourceLanguage(sourceLanguage);

            Dictionary<string, object> config = new Dictionary<string, object>
            {
                { "target_languages", new[] { target } }
            };
            if (!string.IsNullOrEmpty(source))
                config["source_language"] = source;

            string payload = new JavaScriptSerializer().Serialize(new Dictionary<string, object>
            {
                { "text", protectedText },
                { "config", config }
            });

            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(ZoomTranslatorUrl);
            request.Method = "POST";
            request.ContentType = "application/json";
            request.UserAgent = "Mozilla/5.0";
            request.Timeout = 30000;
            request.Headers["Authorization"] = "Bearer " + apiKey;

            byte[] body = Encoding.UTF8.GetBytes(payload);
            using (Stream requestStream = request.GetRequestStream())
                requestStream.Write(body, 0, body.Length);

            string responseJson;
            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            using (Stream stream = response.GetResponseStream())
            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                responseJson = reader.ReadToEnd();

            string translated = ParseZoomResponse(responseJson, target);
            TranslationStats.RecordApiCallEstimated(text);
            ApiUsageTracker.RecordUsageEstimated("Zoom", text);
            return NormalizePunctuation(RestoreTokens(translated, protectedTokens));
        }

        /// <summary>
        /// Maps the internal language code to a Zoom BCP-47 locale code.
        /// Returns null when the language is not supported by Zoom.
        /// </summary>
        private static string ZoomTargetLanguage(string code)
        {
            switch ((code ?? string.Empty).ToLowerInvariant())
            {
                case "zh-cn": return "zh-CN";
                case "zh-tw": return "zh-TW";
                case "en": return "en-US";
                case "ja": return "ja-JP";
                case "ko": return "ko-KR";
                case "fr": return "fr-FR";
                case "de": return "de-DE";
                case "es": return "es-ES";
                default: return null;
            }
        }

        /// <summary>
        /// Maps the internal source language code to a Zoom BCP-47 locale code.
        /// Auto/empty sources default to en-US because this tool translates
        /// English GTAW chat and Zoom requires en-US on one side of a request.
        /// </summary>
        private static string ZoomSourceLanguage(string code)
        {
            if (string.IsNullOrWhiteSpace(code) || string.Equals(code, "auto", StringComparison.OrdinalIgnoreCase))
                return "en-US";

            switch (code.ToLowerInvariant())
            {
                case "zh-cn": return "zh-CN";
                case "zh-tw": return "zh-TW";
                case "en": return "en-US";
                case "ja": return "ja-JP";
                case "ko": return "ko-KR";
                case "fr": return "fr-FR";
                case "de": return "de-DE";
                case "es": return "es-ES";
                default: return "en-US";
            }
        }

        /// <summary>
        /// Extracts the translated text from a Zoom Translator fast-mode
        /// response. The result is a map keyed by target locale code.
        /// </summary>
        private static string ParseZoomResponse(string json, string targetCode)
        {
            JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            IDictionary<string, object> root = serializer.DeserializeObject(json) as IDictionary<string, object>;
            if (root == null)
                throw new InvalidOperationException("Zoom returned an empty response.");

            IDictionary<string, object> result = root.ContainsKey("result") ? root["result"] as IDictionary<string, object> : null;
            IDictionary<string, object> translations = result != null && result.ContainsKey("translations")
                ? result["translations"] as IDictionary<string, object>
                : null;
            if (translations == null || translations.Count == 0)
                throw new InvalidOperationException("Zoom returned no translations.");

            if (translations.ContainsKey(targetCode))
            {
                string value = translations[targetCode] as string;
                if (!string.IsNullOrWhiteSpace(value))
                    return value.Trim();
            }

            // Fall back to the first available translation if the exact locale
            // key is not present.
            foreach (object value in translations.Values)
            {
                string textValue = value as string;
                if (!string.IsNullOrWhiteSpace(textValue))
                    return textValue.Trim();
            }

            throw new InvalidOperationException("Zoom returned an empty translation.");
        }

        /// <summary>
        /// Posts a chat completion request to any OpenAI-compatible endpoint
        /// (DeepSeek, Doubao/Ark, free reverse proxies) and returns the
        /// translation with protected tokens restored.
        /// </summary>
        private static string PostOpenAiCompatible(string url, string text, string targetLanguage, string sourceLanguage, string apiKey, string model, string prompt, string style)
        {
            List<string> protectedTokens = new List<string>();
            string protectedText = ProtectTokens(text, protectedTokens);

            string languageName = GetLanguageDisplayName(targetLanguage);
            string sourceNote = string.IsNullOrWhiteSpace(sourceLanguage)
                ? "Detect the source language automatically."
                : "The source language is " + GetLanguageDisplayName(sourceLanguage) + " (" + sourceLanguage + ").";
            string styleNote = "casual".Equals(style, StringComparison.OrdinalIgnoreCase)
                ? "Use a casual, conversational tone."
                : "formal".Equals(style, StringComparison.OrdinalIgnoreCase)
                    ? "Use a formal, polite and proper tone."
                    : "Use a literary, written and refined tone.";
            string systemPrompt = "You are a chat translator. " + sourceNote + " Translate the user's message into " + languageName + " (" + targetLanguage + "). Output only the translation without any explanations or quotes. Never translate or alter the GTB placeholder tokens. Never translate proper names, player names, place names, brand names, group names or common abbreviations (e.g. OOC, LFG, EMS, SASP); keep them exactly as written. Keep the overall meaning and tone of the original message. " + styleNote;
            systemPrompt = AppendChatContext(systemPrompt, model);
            if (!string.IsNullOrWhiteSpace(prompt))
                systemPrompt += " " + prompt.Trim();

            // Bailian compatible-mode (dashscope) rejects the system role, so
            // send its merged form directly to avoid one failed round-trip.
            bool noSystem = url.IndexOf("dashscope.aliyuncs.com", StringComparison.OrdinalIgnoreCase) >= 0;
            // Index-Translate is trained to answer directly; without
            // enable_thinking=false some prompts make it emit a long chain of
            // thought in place of the translation. The official call_api.py
            // sends this switch on every request.
            bool disableThinking = IsKeylessEndpoint(url);
            string payload = noSystem
                ? BuildNoSystemChatPayload(model, systemPrompt, protectedText, disableThinking)
                : BuildChatPayload(model, systemPrompt, protectedText, disableThinking);

            string responseJson;
            try
            {
                responseJson = SendChatRequestBody(url, payload, apiKey);
            }
            catch (WebException ex)
            {
                string errorBody = ReadErrorBody(ex);
                if (!noSystem && errorBody.IndexOf("Role must be in [user, assistant]", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    // Unknown provider that also rejects the system role -
                    // retry once with the prompt merged into the user message.
                    responseJson = SendChatRequestBody(url, BuildNoSystemChatPayload(model, systemPrompt, protectedText, disableThinking), apiKey);
                }
                else
                {
                    // Surface the provider's actual error body (e.g. "model not
                    // found") so 400/401 failures can be diagnosed from the log.
                    throw new WebException(ex.Message + " | " + errorBody, ex);
                }
            }

            string translated = ParseDeepSeekResponse(responseJson);
            int customIn, customOut;
            int customTotal = ParseUsageTokens(responseJson, out customIn, out customOut);
            TranslationStats.RecordApiCall(customTotal);
            ApiUsageTracker.RecordUsage(model, customIn, customOut);
            return NormalizePunctuation(RestoreTokens(translated, protectedTokens));
        }

        /// <summary>
        /// Builds a chat-completions JSON body with the instructions in the
        /// system role (supported by DeepSeek, Doubao and most gateways).
        /// </summary>
        private static string BuildChatPayload(string model, string systemPrompt, string protectedText, bool disableThinking = false)
        {
            Dictionary<string, object> payload = new Dictionary<string, object>
            {
                { "model", model },
                { "messages", new object[]
                    {
                        new Dictionary<string, object> { { "role", "system" }, { "content", systemPrompt } },
                        new Dictionary<string, object> { { "role", "user" }, { "content", protectedText } }
                    }
                },
                { "temperature", 0.3 },
                { "stream", false },
                { "max_tokens", ComputeMaxTokens(protectedText) }
            };
            if (disableThinking)
                payload["chat_template_kwargs"] = new Dictionary<string, object> { { "enable_thinking", false } };
            return new JavaScriptSerializer().Serialize(payload);
        }

        /// <summary>
        /// Builds a chat-completions JSON body for providers that only accept
        /// the [user, assistant] roles. The instructions are merged into the
        /// user message with explicit markers so the model never translates
        /// the instructions along with the actual text.
        /// </summary>
        private static string BuildNoSystemChatPayload(string model, string systemPrompt, string protectedText, bool disableThinking = false)
        {
            string mergedContent = "<instructions>\n" + systemPrompt
                + "\n</instructions>\n\n<text>\n" + protectedText
                + "\n</text>\n\nOutput ONLY the translation of the <text> content. Never repeat, explain or translate the <instructions>.";
            Dictionary<string, object> payload = new Dictionary<string, object>
            {
                { "model", model },
                { "messages", new object[]
                    {
                        new Dictionary<string, object> { { "role", "user" }, { "content", mergedContent } }
                    }
                },
                { "temperature", 0.3 },
                { "stream", false },
                { "max_tokens", ComputeMaxTokens(protectedText) }
            };
            if (disableThinking)
                payload["chat_template_kwargs"] = new Dictionary<string, object> { { "enable_thinking", false } };
            return new JavaScriptSerializer().Serialize(payload);
        }

        /// <summary>
        /// Computes a max_tokens value that stays inside the provider limits
        /// (most OpenAI-compatible gateways cap it at 3072) while leaving
        /// enough room for the translation output.
        /// </summary>
        private static int ComputeMaxTokens(string text)
        {
            int estimatedInput = Math.Max(1, (text.Length + 3) / 4);
            int needed = Math.Max(256, estimatedInput * 2 + 128);
            return Math.Min(3072, needed);
        }

        /// <summary>
        /// Executes an HTTP request, retrying up to maxRetries times when the
        /// provider answers 429 (rate limited). Free Google Translate and free
        /// Gemini keys are throttled aggressively, so the request waits for
        /// the Retry-After header (or backs off exponentially: 1s, 2s, 4s)
        /// and then tries again instead of failing immediately. When the
        /// retries are exhausted the app enters a cooldown window so it stops
        /// hammering the provider; a later successful request clears it.
        /// </summary>
        private static string SendRequestWithRetry(Func<HttpWebRequest> createRequest, int maxRetries = 3)
        {
            int attempt = 0;
            while (true)
            {
                HttpWebRequest request = createRequest();
                try
                {
                    using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                    using (Stream stream = response.GetResponseStream())
                    using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        ClearRateLimitCooldown();
                        return reader.ReadToEnd();
                    }
                }
                catch (WebException ex)
                {
                    HttpWebResponse error = ex.Response as HttpWebResponse;
                    bool rateLimited = error != null && (int)error.StatusCode == 429;
                    if (!rateLimited || attempt >= maxRetries)
                    {
                        if (rateLimited)
                        {
                            EnterRateLimitCooldown();
                            LogEvent("翻译", "接口限流(429)持续，已自动重试 " + maxRetries + " 次仍失败，暂停翻译 " + (int)RateLimitCooldown.TotalSeconds + " 秒");
                        }
                        throw;
                    }

                    int waitSeconds = 1 << attempt; // 1s, 2s, 4s
                    try
                    {
                        string retryAfter = error.Headers["Retry-After"];
                        int parsed;
                        if (!string.IsNullOrWhiteSpace(retryAfter) && int.TryParse(retryAfter, out parsed) && parsed > 0)
                            waitSeconds = Math.Min(parsed, 30);
                    }
                    catch { /* keep the exponential backoff */ }
                    attempt++;
                    LogEvent("翻译", "接口限流(429)，等待 " + waitSeconds + " 秒后重试");
                    Thread.Sleep(waitSeconds * 1000);
                }
            }
        }

        /// <summary>
        /// Sends a JSON chat-completions body and returns the raw response text.
        /// </summary>
        private static string SendChatRequestBody(string url, string payload, string apiKey)
        {
            return SendRequestWithRetry(() =>
            {
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = "POST";
                request.ContentType = "application/json";
                request.UserAgent = "Mozilla/5.0";
                request.Timeout = 30000;
                // Keyless services (Bilibili Index-Translate) must never receive
                // the API key left over from another provider.
                if (!string.IsNullOrWhiteSpace(apiKey) && !IsKeylessEndpoint(url))
                    request.Headers["Authorization"] = "Bearer " + apiKey;

                byte[] body = Encoding.UTF8.GetBytes(payload);
                using (Stream requestStream = request.GetRequestStream())
                    requestStream.Write(body, 0, body.Length);
                return request;
            });
        }

        /// <summary>
        /// Reads the response body of a failed HTTP request (truncated) so
        /// the real provider error message ends up in the log.
        /// </summary>
        private static string ReadErrorBody(WebException ex)
        {
            try
            {
                if (ex.Response == null)
                    return string.Empty;
                using (Stream stream = ex.Response.GetResponseStream())
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                {
                    string detail = reader.ReadToEnd();
                    return detail.Length > 300 ? detail.Substring(0, 300) + "…" : detail;
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>
        /// Posts the request to the DeepL API, trying the free endpoint first
        /// and then the pro endpoint for paid API keys.
        /// </summary>
        private static string PostDeepL(string json, string apiKey)
        {
            byte[] body = Encoding.UTF8.GetBytes(json);
            WebException lastError = null;
            foreach (string url in new[] { DeepLFreeApiUrl, DeepLProApiUrl })
            {
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = "POST";
                request.ContentType = "application/json";
                request.UserAgent = "Mozilla/5.0";
                request.Timeout = 30000;
                request.Headers["Authorization"] = "DeepL-Auth-Key " + apiKey;
                try
                {
                    using (Stream requestStream = request.GetRequestStream())
                        requestStream.Write(body, 0, body.Length);
                    using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                    using (Stream stream = response.GetResponseStream())
                    using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                        return reader.ReadToEnd();
                }
                catch (WebException ex)
                {
                    lastError = ex;
                    // Try the next endpoint on auth / HTTP errors
                }
            }
            throw new InvalidOperationException("DeepL request failed.", lastError);
        }

        /// <summary>
        /// Maps the internal language codes to DeepL target language codes.
        /// </summary>
        private static string DeepLTargetLanguage(string code)
        {
            switch ((code ?? string.Empty).ToLowerInvariant())
            {
                case "zh-cn": return "ZH";
                case "zh-tw": return "ZH-HANT";
                case "en": return "EN";
                case "ja": return "JA";
                case "ko": return "KO";
                case "fr": return "FR";
                case "de": return "DE";
                case "es": return "ES";
                case "ru": return "RU";
                default: return "EN";
            }
        }

        /// <summary>
        /// Maps the internal language codes to DeepL source language codes.
        /// Returns null for unknown languages (DeepL auto-detects).
        /// </summary>
        private static string DeepLSourceLanguage(string code)
        {
            switch ((code ?? string.Empty).ToLowerInvariant())
            {
                case "zh-cn": return "ZH";
                case "zh-tw": return "ZH-HANT";
                case "en": return "EN";
                case "ja": return "JA";
                case "ko": return "KO";
                case "fr": return "FR";
                case "de": return "DE";
                case "es": return "ES";
                case "ru": return "RU";
                default: return null;
            }
        }

        /// <summary>
        /// Some providers echo the XML-style envelope used when the system role
        /// is rejected (the prompt merges instructions and text with
        /// &lt;instructions&gt; / &lt;text&gt; markers). A model occasionally
        /// appends a stray "&lt;/text&gt;" to its answer, which then leaks into
        /// the chat. Strip any such envelope tag from the translated text.
        /// </summary>
        private static string StripEnvelopeTags(string text)
        {
            if (string.IsNullOrEmpty(text))
                return text;

            string cleaned = Regex.Replace(text, @"<\s*/?\s*(?:text|instructions)\s*>", string.Empty, RegexOptions.IgnoreCase);
            return cleaned == text ? text : cleaned.Trim();
        }

        /// <summary>
        /// Converts full-width punctuation in the translated text back to the
        /// half-width characters used in the original English message.
        /// </summary>
        private static string NormalizePunctuation(string text)
        {
            if (string.IsNullOrEmpty(text))
                return text;

            text = text.Replace('，', ',').Replace('。', '.').Replace('？', '?').Replace('！', '!')
                       .Replace('：', ':').Replace('；', ';').Replace('（', '(').Replace('）', ')')
                       .Replace('、', ',').Replace('“', '"').Replace('”', '"').Replace('‘', '\'').Replace('’', '\'');
            return text;
        }

        /// <summary>
        /// Replaces timestamps and links with placeholder tokens, protects the
        /// bracket characters ( ) [ ] themselves, and protects proper nouns /
        /// special terms, so the translator cannot convert or drop them while
        /// still translating the rest of the text.
        /// </summary>
        private static string ProtectTokens(string text, List<string> protectedTokens)
        {
            foreach (string noun in SpecialNouns)
            {
                Regex nounPattern = new Regex(@"\b" + Regex.Escape(noun) + @"\b", RegexOptions.IgnoreCase);
                text = nounPattern.Replace(text, match =>
                {
                    string token = "GTB" + protectedTokens.Count;
                    protectedTokens.Add(match.Value);
                    return token;
                });
            }

            // Protect runs of capitalized words - likely proper names
            // (e.g. "John Smith") so Google does not translate them.
            Regex capitalizedRun = new Regex(@"\b[A-Z][a-zA-Z]+(?:\s+[A-Z][a-zA-Z]+){1,3}\b");
            text = capitalizedRun.Replace(text, match =>
            {
                string token = "GTB" + protectedTokens.Count;
                protectedTokens.Add(match.Value);
                return token;
            });

            // Protect a single capitalized name after common speech verbs
            // (e.g. "saw John", "met Sarah").
            Regex nameAfterVerb = new Regex(@"(?i)\b(saw|met|said|called|asked|told|greeted|noticed|spotted)\s+([A-Z][a-z]+)\b");
            text = nameAfterVerb.Replace(text, match =>
            {
                string token = "GTB" + protectedTokens.Count;
                protectedTokens.Add(match.Groups[2].Value);
                return match.Groups[1].Value + " " + token;
            });

            return ProtectedPattern.Replace(text, match =>
            {
                string token = "GTB" + protectedTokens.Count;
                protectedTokens.Add(match.Value);
                return token;
            });
        }

        /// <summary>
        /// Restores the original tokens from their placeholder tokens.
        /// Replaced in reverse order so that GTB10+ is not partially
        /// matched by the shorter GTB1..GTB9 tokens.
        /// </summary>
        private static string RestoreTokens(string text, List<string> protectedTokens)
        {
            for (int i = protectedTokens.Count - 1; i >= 0; i--)
                text = text.Replace("GTB" + i, protectedTokens[i]);
            return text;
        }

        private static string ParseTranslation(string json)
        {
            JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            object root = serializer.DeserializeObject(json);
            object[] rootArray = root as object[];
            if (rootArray == null || rootArray.Length == 0)
                return string.Empty;

            object[] segments = rootArray[0] as object[];
            if (segments == null)
                return string.Empty;

            StringBuilder result = new StringBuilder();
            foreach (object segment in segments)
            {
                object[] part = segment as object[];
                if (part != null && part.Length > 0 && part[0] != null)
                    result.Append(part[0].ToString());
            }

            return result.ToString();
        }

        private static string ParseDeepSeekResponse(string json)
        {
            JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            IDictionary<string, object> root = serializer.DeserializeObject(json) as IDictionary<string, object>;
            if (root == null || root.ContainsKey("error"))
                throw new InvalidOperationException("DeepSeek returned an error response.");

            object[] choices = root["choices"] as object[];
            if (choices == null || choices.Length == 0)
                throw new InvalidOperationException("DeepSeek returned no choices.");

            IDictionary<string, object> firstChoice = choices[0] as IDictionary<string, object>;
            IDictionary<string, object> message = firstChoice != null && firstChoice.ContainsKey("message")
                ? firstChoice["message"] as IDictionary<string, object>
                : null;
            string content = message != null && message.ContainsKey("content") ? message["content"] as string : null;
            if (string.IsNullOrWhiteSpace(content))
                throw new InvalidOperationException("DeepSeek returned an empty translation.");

            return content.Trim();
        }

        /// <summary>
        /// Extracts the total token usage from an OpenAI-compatible response.
        /// Returns 0 when the response does not carry a usage object.
        /// </summary>
        private static int ParseUsageTokens(string json)
        {
            int input;
            int output;
            return ParseUsageTokens(json, out input, out output);
        }

        /// <summary>
        /// Extracts token usage from an OpenAI-compatible response.
        /// Returns the total token count and fills the input / output counters
        /// (used for per-model daily usage charts). Missing fields default to 0.
        /// </summary>
        private static int ParseUsageTokens(string json, out int inputTokens, out int outputTokens)
        {
            inputTokens = 0;
            outputTokens = 0;
            try
            {
                JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                IDictionary<string, object> root = serializer.DeserializeObject(json) as IDictionary<string, object>;
                if (root != null && root.ContainsKey("usage"))
                {
                    IDictionary<string, object> usage = root["usage"] as IDictionary<string, object>;
                    if (usage != null)
                    {
                        if (usage.ContainsKey("prompt_tokens"))
                        {
                            object prompt = usage["prompt_tokens"];
                            if (prompt != null)
                                inputTokens = Convert.ToInt32(prompt);
                        }
                        if (usage.ContainsKey("completion_tokens"))
                        {
                            object completion = usage["completion_tokens"];
                            if (completion != null)
                                outputTokens = Convert.ToInt32(completion);
                        }
                        if (usage.ContainsKey("total_tokens"))
                        {
                            object value = usage["total_tokens"];
                            if (value != null)
                                return Convert.ToInt32(value);
                        }
                    }
                }
            }
            catch
            {
                // usage is optional; fall through to 0
            }

            return inputTokens + outputTokens;
        }

        /// <summary>
        /// A single cached translation shown in the overview page.
        /// </summary>
        public class TranslationCacheEntry
        {
            public string Source { get; set; }
            public string Translation { get; set; }
        }
    }
}
